using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Infrastructure.Manifest;
using Umbraco.Community.BlockPreview;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.BlockPreviews.Tests;

public sealed class BlockPreviewThemeTests
{
    [Fact]
    public async Task Razor_and_AppBlocks_previews_use_the_winning_theme_for_each_alias()
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.Configure<HostingSettings>(options => options.ApplicationVirtualPath = "/portal");
        services.AddSingleton(new SiteThemeCatalog([
            new SiteTheme("website", "bundled", "bundled", Stylesheet: "/bundled.css"),
            new SiteTheme("Website", "host", "host", Stylesheet: "/custom.css"),
            new SiteTheme("second", "other", "other", Stylesheet: "/second.css"),
        ]));
        BlockPreviews.Configure(services);

        using var provider = services.BuildServiceProvider();
        string[] expected = ["/portal/custom.css", "/portal/second.css"];
        var options = provider.GetRequiredService<IOptions<BlockPreviewOptions>>().Value;
        // Razor previews also load the grid geometry the shared blockgrid partials need, whatever the theme.
        string[] razor = ["/portal/App_Plugins/BlockPreviews.Host/block-grid.css", .. expected];
        foreach (var editor in new[] { options.BlockGrid, options.BlockList, options.RichText, options.SingleBlock })
            Assert.Equal(razor, editor.Stylesheets);
        var reader = provider.GetRequiredService<IPackageManifestReader>();
        var manifest = Assert.Single(await reader.ReadPackageManifestsAsync());
        var entry = Assert.IsType<JsonElement>(Assert.Single(manifest.Extensions));
        Assert.Equal(expected, entry.GetProperty("meta").GetProperty("stylesheets").Deserialize<string[]>());
    }
}
