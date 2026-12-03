using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Community.BlockPreview.Controllers;

namespace UmbracoAppHost.BlockPreviews;

/// <summary>Applies the site's registered block aliases and theme styles to backoffice previews.</summary>
[AppHostCompanion(typeof(BlockPreviewApiController), "Umbraco.Community.BlockPreview")]
public sealed class BlockPreviewsPlugin : IComposer, IAppHostPlugin
{
    public void Compose(IUmbracoBuilder builder) => builder.AddAppHostPlugin(this);

    public void ConfigureServices(IUmbracoBuilder builder, IConfiguration configuration)
    {
        BlockPreviews.Configure(builder.Services);
        builder.AddNotificationHandler<UmbracoApplicationStartedNotification, BlockPreviews.BlockPreviewPluginAliases>();
    }
}
