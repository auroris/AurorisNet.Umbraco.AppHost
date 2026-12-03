using System.Reflection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using uSync.BackOffice;

namespace UmbracoAppHost.Hosting;

internal sealed class ReinstallBaseline(IReadOnlyList<Assembly> assemblies)
{
    public IReadOnlyList<Assembly> Assemblies { get; } = assemblies;
    public HashSet<Guid> Keys { get; } = assemblies.Append(typeof(ReinstallBaseline).Assembly).Distinct()
        .SelectMany(USyncExportLedger.Read).Select(item => item.Key).ToHashSet();
}

internal sealed class ReinstallFailure(string description, string remedy, string detail, Exception? cause = null)
    : InvalidOperationException(detail, cause)
{
    internal string Description { get; } = description;
    internal string Remedy { get; } = remedy;
}

internal static class ReinstallPlugin
{
    internal static void Register(IUmbracoBuilder builder, bool managed, ReinstallBaseline baseline, string skippedImportMessage)
    {
        builder.Services.AddSingleton(baseline);
        builder.Services.TryAddSingleton<ReinstallUpgrade>();
        if (managed) builder.Services.TryAddScoped<ReinstallDatabase>();
        builder.Services.TryAddSingleton(provider => new ReinstallImportMonitor(provider.GetRequiredService<ILogger<ReinstallImportMonitor>>(), skippedImportMessage));
        builder.AddNotificationAsyncHandler<UnattendedInstallNotification, ReinstallNotifications>();
        // Application registrations can precede AppHost. Restore groups with their original
        // keys before any application handler can create a group of the same name.
        builder.Services.Insert(0, ServiceDescriptor.Transient<
            Umbraco.Cms.Core.Events.INotificationAsyncHandler<uSyncImportStartingNotification>, ReinstallNotifications>());
        builder.AddNotificationAsyncHandler<uSyncImportCompletedNotification, ReinstallNotifications>();
    }

    internal static async Task PrepareAsync(WebApplication app, string root, bool managedSqlite, string? hostExport,
        IEnumerable<Assembly> themes, Action<string> checkWorkingFolder)
    {
        var upgrade = app.Services.GetRequiredService<ReinstallUpgrade>();
        await upgrade.PrepareAsync(root, managedSqlite, hostExport, themes, checkWorkingFolder, app.Lifetime.ApplicationStopping);
        app.Use(async (context, next) =>
        {
            if (!upgrade.Closed) { await next(context); return; }
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            if (context.RequestServices.GetRequiredService<Umbraco.Cms.Core.Services.IRuntimeState>().Level == Umbraco.Cms.Core.RuntimeLevel.BootFailed)
            {
                await context.Response.WriteAsync("This site's upgrade failed. The site log has the details.");
                return;
            }
            context.Response.Headers.RetryAfter = "60";
            await context.Response.WriteAsync("This site is being upgraded. Please try again shortly.");
        });
    }
}
