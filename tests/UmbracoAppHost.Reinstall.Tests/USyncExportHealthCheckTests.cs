using System.Xml.Linq;
using AurorisNet.AppBlocks.Setup;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.HealthChecks;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Hosting;
using uSync.BackOffice;
using uSync.BackOffice.SyncHandlers.Models;

namespace UmbracoAppHost.Reinstall.Tests;

[Collection("Umbraco hosts")]
public sealed class USyncExportHealthCheckTests
{
    [Fact]
    public async Task Backoffice_check_compares_live_entities_with_matching_content_and_media_exports()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly },
            TestContext.Current.CancellationToken);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var check = Assert.Single(services.GetRequiredService<HealthCheckCollection>().OfType<USyncExportHealthCheck>());
        var content = services.GetRequiredService<IContentService>();
        var media = services.GetRequiredService<IMediaService>();
        var pageType = new ContentType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root) {
            Alias = "coveragePage", Name = "Coverage page", AllowedAsRoot = true,
        };
        Assert.True((await services.GetRequiredService<IContentTypeService>().CreateAsync(pageType, Constants.Security.SuperUserKey)).Success);
        IContent CreatePage(string name)
        {
            var item = content.Create(name, Constants.System.Root, pageType.Alias);
            Assert.True(content.Save(item).Success);
            return item;
        }
        var page = CreatePage("Coverage & draft");
        var mediaItem = media.CreateMedia("Coverage folder", Constants.System.Root, Constants.Conventions.MediaTypes.Folder);
        Assert.True(media.Save(mediaItem).Success);
        var folder = Path.Combine(site.InstanceRoot, "uSync");
        var handlers = services.GetRequiredService<ISyncHandlerFactory>()
            .GetValidHandlers(new SyncHandlerOptions { Action = HandlerActions.Export })
            .Where(pair => pair.Handler.DefaultFolder is "Content" or "Media");
        var actions = await services.GetRequiredService<ISyncService>().ExportAsync(folder, handlers, null);
        Assert.All(actions, action => Assert.True(action.Success, action.Message));
        Assert.All(await check.GetStatusAsync(), status => Assert.True(status.ResultType == StatusResultType.Success, status.Message));

        // Export on save is off on this fixture. These two intentionally have no working file.
        var trashed = CreatePage("Recycled page");
        Assert.True(content.MoveToRecycleBin(trashed).Success);
        var owned = CreatePage("Installer-owned data source");
        services.GetRequiredService<IKeyValueService>().SetValue(OwnedNodeInstaller.StoreKey(owned.Key), "installed");

        string[] ExportFiles(string kind, Guid key) => Directory.EnumerateFiles(Path.Combine(folder, kind), "*.config", SearchOption.AllDirectories)
            .Where(file => XElement.Load(file) is { } root && root.Name == kind && (Guid?)root.Attribute("Key") == key).ToArray();
        var pageFile = Assert.Single(ExportFiles("Content", page.Key));
        var mediaFile = Assert.Single(ExportFiles("Media", mediaItem.Key));
        var originalPage = XElement.Load(pageFile);
        var originalMedia = XElement.Load(mediaFile);
        new XElement("Empty", new XAttribute("Key", page.Key), new XAttribute("Change", "Rename")).Save(pageFile);
        new XElement("Content", new XAttribute("Key", mediaItem.Key)).Save(mediaFile);
        var statuses = (await check.GetStatusAsync()).ToArray();
        var pages = Assert.Single(statuses, s => s.Message?.StartsWith("Pages") == true);
        Assert.Equal(StatusResultType.Warning, pages.ResultType);
        Assert.Contains("1 of ", pages.Message);
        Assert.Contains(page.Key.ToString(), pages.Message);
        Assert.Contains("Coverage &amp; draft", pages.Message);
        var mediaStatus = Assert.Single(statuses, s => s.Message?.StartsWith("Media") == true);
        Assert.Equal(StatusResultType.Warning, mediaStatus.ResultType);
        Assert.Contains(mediaItem.Key.ToString(), mediaStatus.Message);

        var nested = Directory.CreateDirectory(Path.Combine(folder, "Content", "nested"));
        originalPage.Save(Path.Combine(nested.FullName, "restored.config"));
        originalMedia.Save(mediaFile);
        Assert.All(await check.GetStatusAsync(), status => Assert.True(status.ResultType == StatusResultType.Success, status.Message));

        var shipped = USyncExportLedger.Read(UmbracoAppHost.Themes.ThemeLibrary.For(typeof(UmbracoAppHost.Reports.ReportsPlugin))).Single(entry => entry.Kind == "Content" && entry.Alias == "Data sources");
        foreach (var file in ExportFiles("Content", shipped.Key)) System.IO.File.Delete(file);
        var missingShipped = Assert.Single(await check.GetStatusAsync(), s => s.Message?.StartsWith("Pages") == true);
        Assert.Equal(StatusResultType.Success, missingShipped.ResultType);
    }

    [Fact]
    public async Task The_running_site_exports_what_nobody_exported_and_records_what_is_left()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly }, ct);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var media = services.GetRequiredService<IMediaService>();
        var folder = media.CreateMedia("diagrams", Constants.System.Root, Constants.Conventions.MediaTypes.Folder);
        Assert.True(media.Save(folder).Success);
        var contents = services.GetRequiredService<IContentService>();
        var page = contents.Create("Imported page", Constants.System.Root, "webPage");
        page.SetCultureName("Imported page", "en");
        Assert.True(contents.Save(page).Success);
        var blueprint = contents.Create("Starting text", Constants.System.Root, "webPage");
        blueprint.SetCultureName("Starting text", "en");
#pragma warning disable CS0618 // The replacement takes a management model. uSync itself saves blueprints this way.
        contents.SaveBlueprint(blueprint, null);
#pragma warning restore CS0618

        var coverage = services.GetRequiredService<USyncExportCoverage>();
        var missing = (await coverage.CheckAsync(ct)).SelectMany(section => section.Missing).Select(item => item.Key).ToArray();
        Assert.Equal(new[] { folder.Key, page.Key, blueprint.Key }.Order(), missing.Order());
        USyncExportCoverage.WriteResult(site.InstanceRoot, await coverage.CheckAsync(ct));
        Assert.Equal(3, USyncExportCoverage.ReadResult(site.InstanceRoot)!.Missing);

        await site.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<USyncExportKeeper>().Single().RunAsync(ct);
        Assert.Empty((await coverage.CheckAsync(ct)).SelectMany(section => section.Missing));
        Assert.Equal(0, USyncExportCoverage.ReadResult(site.InstanceRoot)!.Missing);
    }
}
