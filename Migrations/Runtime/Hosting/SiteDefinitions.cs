using AurorisNet.AppBlocks.Setup;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using uSync.BackOffice;

namespace UmbracoAppHost.Hosting;

/// <summary>Published after uSync and AppBlocks definitions are available for application installers.</summary>
public sealed class DefinitionsReadyNotification : INotification;

public sealed class SiteDefinitions(BlockGridAllowances allowances, IEventAggregator events, IServiceProvider services)
    : INotificationAsyncHandler<UmbracoApplicationStartingNotification>
{
    public async Task HandleAsync(UmbracoApplicationStartingNotification notification, CancellationToken ct)
    {
        if (notification.RuntimeLevel != RuntimeLevel.Run) return;
        var upgrade = services.GetRequiredService<ReinstallUpgrade>();
        upgrade.VerifyFirstImport(services);
        await allowances.ApplyAsync(ct);
        await events.PublishAsync(new DefinitionsReadyNotification(), ct);
        await upgrade.FinishAsync(services, ct);
    }
}

internal sealed class ReinstallNotifications(ReinstallUpgrade upgrade, ReinstallImportMonitor import, IServiceProvider services)
    : INotificationAsyncHandler<UnattendedInstallNotification>, INotificationAsyncHandler<uSyncImportStartingNotification>,
      INotificationAsyncHandler<uSyncImportCompletedNotification>
{
    public Task HandleAsync(UnattendedInstallNotification notification, CancellationToken ct) => upgrade.RestoreUsersAsync(services, ct);
    public async Task HandleAsync(uSyncImportStartingNotification notification, CancellationToken ct)
    {
        // Umbraco can reach its post-migration start without raising UnattendedInstallNotification.
        await upgrade.RestoreUsersAsync(services, ct);
        await upgrade.RestoreGroupsAsync(services, ct);
    }
    public Task HandleAsync(uSyncImportCompletedNotification notification, CancellationToken ct) => import.HandleAsync(notification, ct);
}
