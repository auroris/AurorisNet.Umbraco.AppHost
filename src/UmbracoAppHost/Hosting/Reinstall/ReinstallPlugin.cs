using UmbracoAppHost.Themes;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using uSync.BackOffice;

namespace UmbracoAppHost.Hosting;

internal sealed class ReinstallBaseline(IReadOnlyList<ThemeLibrary> assemblies)
{
    public IReadOnlyList<ThemeLibrary> Assemblies { get; } = assemblies;
    public HashSet<Guid> Keys { get; } = assemblies.Append(new ThemeLibrary(typeof(ReinstallBaseline).Assembly)).Distinct()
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
        builder.Services.TryAddScoped<UmbracoRelationWriter>();
        if (managed) builder.Services.TryAddScoped<ReinstallDatabase>();
        builder.Services.TryAddSingleton(provider => new ReinstallImportMonitor(provider.GetRequiredService<ILogger<ReinstallImportMonitor>>(), skippedImportMessage));
        builder.AddNotificationAsyncHandler<UnattendedInstallNotification, ReinstallNotifications>();
        // Application registrations can precede AppHost. Restore groups with their original
        // keys before any application handler can create a group of the same name.
        builder.Services.Insert(0, ServiceDescriptor.Transient<
            Umbraco.Cms.Core.Events.INotificationAsyncHandler<uSyncImportStartingNotification>, ReinstallNotifications>());
        builder.AddNotificationAsyncHandler<uSyncImportCompletedNotification, ReinstallNotifications>();
    }

    internal const string UpgradingHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta http-equiv="refresh" content="15">
        <title>Site upgrade in progress / Mise à jour en cours</title>
        <style>body{font:1rem/1.55 system-ui,sans-serif;max-width:40rem;margin:10vh auto;padding:0 1.5rem;color:#202631}h1{font-size:1.75rem;margin-bottom:.5rem}p{color:#415064}.fr{margin-top:2rem;padding-top:1.5rem;border-top:1px solid #d7dde6}</style>
        </head><body><main>
        <section lang="en"><h1>Site upgrade in progress</h1><p>This site is being upgraded. This page will refresh automatically, or you can try again shortly.</p></section>
        <section class="fr" lang="fr"><h1>Mise à jour du site en cours</h1><p>Ce site est en cours de mise à jour. Cette page se rafraîchira automatiquement, ou vous pouvez réessayer dans un instant.</p></section>
        </main></body></html>
        """;

    internal const string UpgradeFailedHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Site upgrade stopped / Échec de la mise à jour</title>
        <style>body{font:1rem/1.55 system-ui,sans-serif;max-width:40rem;margin:10vh auto;padding:0 1.5rem;color:#202631}h1{font-size:1.75rem;margin-bottom:.5rem}p{color:#415064}.fr{margin-top:2rem;padding-top:1.5rem;border-top:1px solid #d7dde6}</style>
        </head><body><main>
        <section lang="en"><h1>Site upgrade failed</h1><p>This site's upgrade could not complete. Check the site log for details, resolve the problem, and restart the site.</p></section>
        <section class="fr" lang="fr"><h1>Échec de la mise à jour du site</h1><p>La mise à jour de ce site n’a pas pu se terminer. Consultez le journal du site pour plus de détails, corrigez le problème, puis redémarrez le site.</p></section>
        </main></body></html>
        """;

    internal static async Task PrepareAsync(WebApplication app, string root, bool managedSqlite, string? hostExport,
        IEnumerable<ThemeLibrary> themes, Action<string> checkWorkingFolder)
    {
        var upgrade = app.Services.GetRequiredService<ReinstallUpgrade>();
        await upgrade.PrepareAsync(root, managedSqlite, hostExport, themes, checkWorkingFolder, app.Lifetime.ApplicationStopping);
        app.Use(async (context, next) =>
        {
            if (!upgrade.Closed) { await next(context); return; }
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            if (context.RequestServices.GetRequiredService<Umbraco.Cms.Core.Services.IRuntimeState>().Level == Umbraco.Cms.Core.RuntimeLevel.BootFailed)
            {
                if (!HttpMethods.IsHead(context.Request.Method))
                    await context.Response.WriteAsync(UpgradeFailedHtml);
                return;
            }
            context.Response.Headers.RetryAfter = "15";
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.WriteAsync(UpgradingHtml);
        });
    }
}
