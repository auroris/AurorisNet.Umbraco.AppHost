using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Infrastructure.Manifest;
using Umbraco.Community.BlockPreview;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;
using UmbracoAppHost.WebsiteTheme;

namespace UmbracoAppHost.Tests;

public sealed class BlockPreviewThemeTests
{
    [Fact]
    public async Task Razor_and_AppBlocks_previews_use_the_winning_theme_for_each_alias()
    {
        var services = new ServiceCollection();
        services.AddOptions();
        services.Configure<HostingSettings>(options => options.ApplicationVirtualPath = "/portal");
        services.AddSingleton(new SiteTheme("Website", "host", "host", Stylesheet: "/custom.css"));
        services.AddSingleton(new AppHostPluginRegistration(new WebsiteThemePlugin()));
        services.AddSingleton(new SiteTheme("website", "bundled", "bundled", Stylesheet: "/bundled.css",
            Assembly: typeof(WebsiteThemePlugin).Assembly));
        services.AddSingleton(new SiteTheme("second", "other", "other", Stylesheet: "/second.css"));
        services.AddSingleton(SiteThemeCatalog.Create);
        BlockPreviews.Configure(services);

        using var provider = services.BuildServiceProvider();
        string[] expected = ["/portal/custom.css", "/portal/second.css"];
        var options = provider.GetRequiredService<IOptions<BlockPreviewOptions>>().Value;
        foreach (var editor in new[] { options.BlockGrid, options.BlockList, options.RichText, options.SingleBlock })
            Assert.Equal(expected, editor.Stylesheets);
        var reader = provider.GetRequiredService<IPackageManifestReader>();
        var manifest = Assert.Single(await reader.ReadPackageManifestsAsync());
        var entry = Assert.IsType<JsonElement>(Assert.Single(manifest.Extensions));
        Assert.Equal(expected, entry.GetProperty("meta").GetProperty("stylesheets").Deserialize<string[]>());
    }
}
