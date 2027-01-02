using UmbracoAppHost.Themes;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using uSync.BackOffice;
using uSync.BackOffice.Services;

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
        builder.Services.TryAddScoped<USyncExportCoverage>();
        if (managed)
        {
            builder.Services.TryAddScoped<ReinstallDatabase>();
            builder.Services.AddHostedService<USyncExportKeeper>();
        }
        builder.Services.TryAddSingleton(provider => new ReinstallImportMonitor(provider.GetRequiredService<ISyncEventService>(), provider.GetRequiredService<ILogger<ReinstallImportMonitor>>(), skippedImportMessage));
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
        <title>Site upgrade failed / Échec de la mise à jour</title>
        <style>body{font:1rem/1.55 system-ui,sans-serif;max-width:40rem;margin:10vh auto;padding:0 1.5rem;color:#202631}h1{font-size:1.75rem;margin-bottom:.5rem}p{color:#415064}.fr{margin-top:2rem;padding-top:1.5rem;border-top:1px solid #d7dde6}</style>
        </head><body><main>
        <section lang="en"><h1>Site upgrade failed</h1><p>The site upgrade could not complete. Check the site log for details, resolve the problem, and restart the site.</p></section>
        <section class="fr" lang="fr"><h1>Échec de la mise à jour du site</h1><p>La mise à jour de ce site n’a pas pu se terminer. Consultez le journal du site pour plus de détails, corrigez le problème, puis redémarrez le site.</p></section>
        </main></body></html>
        """;

    internal const string InstallFailedHtml = """
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Installation did not finish / Installation inachevée</title>
        <style>body{font:1rem/1.55 system-ui,sans-serif;max-width:40rem;margin:10vh auto;padding:0 1.5rem;color:#202631}h1{font-size:1.75rem;margin-bottom:.5rem}p{color:#415064}.fr{margin-top:2rem;padding-top:1.5rem;border-top:1px solid #d7dde6}</style>
        </head><body><main>
        <section lang="en"><h1>Installation did not finish</h1><p>Correct the cause in the site log. Then stop the site, delete the data and uSync folders of its instance, and start it again.</p></section>
        <section class="fr" lang="fr"><h1>Installation inachevée</h1><p>Corrigez la cause indiquée dans le journal du site. Arrêtez ensuite le site, supprimez les dossiers data et uSync de son instance, puis redémarrez-le.</p></section>
        </main></body></html>
        """;

    /// <summary>What to do after a first installation that did not finish. Nobody has used the site yet, so nothing in it is worth a repair.</summary>
    internal static string StartAgain(string? root)
        => $"If restarting does not finish the first installation, stop the site, delete the data and uSync folders in {root ?? "its instance"}, empty a CMS database that is on a server, and start it again.";

    internal static async Task PrepareAsync(WebApplication app, string root, string? hostExport,
        IEnumerable<ThemeLibrary> themes, Action<string> checkWorkingFolder)
    {
        var upgrade = app.Services.GetRequiredService<ReinstallUpgrade>();
        await upgrade.PrepareAsync(root, hostExport, themes, checkWorkingFolder, app.Lifetime.ApplicationStopping);
        app.Use(async (context, next) =>
        {
            if (!upgrade.Closed && !upgrade.FirstInstallation) { await next(context); return; }
            var failed = context.RequestServices.GetRequiredService<Umbraco.Cms.Core.Services.IRuntimeState>().Level == Umbraco.Cms.Core.RuntimeLevel.BootFailed;
            if (!upgrade.Closed && !failed) { await next(context); return; }
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "text/html; charset=utf-8";
            if (failed)
            {
                if (!HttpMethods.IsHead(context.Request.Method))
                    await context.Response.WriteAsync(upgrade.FirstInstallation ? InstallFailedHtml : UpgradeFailedHtml);
                return;
            }
            context.Response.Headers.RetryAfter = "15";
            if (!HttpMethods.IsHead(context.Request.Method))
                await context.Response.WriteAsync(UpgradingHtml);
        });
    }
}
