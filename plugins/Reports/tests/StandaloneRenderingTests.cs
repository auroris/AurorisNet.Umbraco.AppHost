using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.Documents.PaperReports;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Tests;

[Collection("Reports sites")]
public sealed class StandaloneRenderingTests
{
    [Fact]
    public async Task A_native_member_can_open_a_report_page_with_a_host_theme_and_no_Authentication()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = GetType().Assembly, FirstBootGroup = "Settings",
            WaitForAdministratorRename = false, UseInstallSnapshot = false,
            ConfigureBuilder = builder => builder.Services.AddSingleton(new SiteTheme(
                "host", "HostReportLayout.cshtml", "HostReportSignIn.cshtml") { IsDefault = true }),
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        Assert.Null(services.GetService<IMemberBackOfficeLink>());
        var templates = services.GetRequiredService<ITemplateService>();
        Assert.True((await templates.CreateAsync("Host report layout", "HostReportLayout",
            "@inherits UmbracoViewPage\n<main>@RenderBody()</main>", Constants.Security.SuperUserKey)).Success);
        Assert.True((await templates.CreateAsync("Host sign in", "HostReportSignIn",
            "@inherits UmbracoViewPage\n@{ IgnoreBody(); }\n<p>Host sign-in</p>", Constants.Security.SuperUserKey)).Success);
        var content = services.GetRequiredService<IContentService>();
        var page = content.Create("Reports", Constants.System.Root, "reportPage");
        page.SetValue("reportName", "example");
        Publish(content, page);
        await site.WaitForPublishedAsync(page.Key);

        using var anonymous = site.CreateClient();
        Assert.Contains("Host sign-in", await anonymous.GetStringAsync("/", cancellation));
        using var signedIn = await site.SignInMemberAsync(site.CreateMember("native-reader", "reader@example.test", "Reader"));
        var html = await signedIn.GetStringAsync("/", cancellation);
        Assert.Contains("<interactive-report report=\"example\"", html);
        Assert.DoesNotContain("Host sign-in", html);
    }

    [Fact]
    public async Task The_installed_paper_template_downloads_rows_without_discovery_or_a_theme()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = GetType().Assembly, FirstBootGroup = "Settings",
            WaitForAdministratorRename = false, UseInstallSnapshot = false,
            Settings = { [PaperReportTemplates.AllowAllTemplatesSetting] = "false" },
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        Assert.Empty(services.GetRequiredService<SiteThemeCatalog>().Themes);
        var paperType = services.GetRequiredService<IContentTypeService>().Get("paperReport")!;
        Assert.Equal("TabularPaperReport", Assert.Single(paperType.AllowedTemplates!).Alias);
        Assert.Equal("TabularPaperReport", paperType.DefaultTemplate?.Alias);

        var content = services.GetRequiredService<IContentService>();
        var root = content.Create("Sources", Constants.System.Root, "dataSources");
        Publish(content, root);
        var source = content.Create("Directory rows", root.Id, "sqlDataSource");
        source.SetValue("alias", "rows");
        source.SetValue("access", "Not public");
        source.SetValue("connection", ConnectionCatalog.UmbracoConnection);
        source.SetValue("source", "SELECT 1 AS ID, '<Sample>' AS TITLE");
        source.SetValue("keyColumns", "ID");
        Publish(content, source);
        await site.WaitForPublishedAsync(source.Key);
        var paper = content.Create("Directory", root.Id, "paperReport");
        paper.SetValue("dataSource", source.Key.ToString());
        Publish(content, paper);
        await site.WaitForPublishedAsync(paper.Key);

        using var reader = await site.SignInMemberAsync(site.CreateMember("paper-reader", "paper@example.test", "Reader"));
        using var download = await site.DownloadPaperReportAsync(reader, paper.Key, "?format=html");
        var html = await download.Content.ReadAsStringAsync(cancellation);
        Assert.True(download.IsSuccessStatusCode, html);
        Assert.Contains("<h1>Directory</h1>", html);
        Assert.Contains("<th scope=\"col\">TITLE</th>", html);
        Assert.Contains("<td>&lt;Sample&gt;</td>", html);

        // A host can still have the old allowed template in its overlay and on published documents.
        var previous = (await services.GetRequiredService<ITemplateService>().GetAsync("ReportPage"))!;
        paperType.AllowedTemplates = [paperType.DefaultTemplate!, previous];
        Assert.True((await services.GetRequiredService<IContentTypeService>().UpdateAsync(paperType, Constants.Security.SuperUserKey)).Success);
        paper.TemplateId = previous.Id;
        Publish(content, paper);
        using var legacy = await site.DownloadPaperReportAsync(reader, paper.Key, "?format=html");
        var legacyHtml = await legacy.Content.ReadAsStringAsync(cancellation);
        Assert.True(legacy.IsSuccessStatusCode, legacyHtml);
        Assert.Contains("<td>&lt;Sample&gt;</td>", legacyHtml);
    }

    private static void Publish(IContentService content, IContent node)
    {
#pragma warning disable CS0618
        Assert.True(content.Save(node).Success);
        var result = content.Publish(node, ["*"]);
#pragma warning restore CS0618
        Assert.True(result.Success, $"Could not publish {node.Name}: {result.Result}.");
    }
}
