using AurorisNet.AppBlocks.Blocks;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Application;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Pages.Tests;

[Collection("Pages sites")]
public sealed class WebPagesHttpTests
{
    [Fact]
    public async Task The_website_home_and_web_page_render_their_own_blocks_and_child_links_under_the_host_layout()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = GetType().Assembly, FirstBootGroup = "Settings", WaitForAdministratorRename = false,
            VirtualPath = "/portal", ConfigureBuilder = builder => builder.Services.AddSingleton(
                new SiteTheme("host", "TestPageLayout.cshtml", "SignIn.cshtml") { IsDefault = true }),
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var templates = services.GetRequiredService<ITemplateService>();
        Assert.True((await templates.CreateAsync("Test page layout", "TestPageLayout",
            "@inherits UmbracoViewPage\n<html><head></head><body><main>@RenderBody()</main></body></html>", Constants.Security.SuperUserKey)).Success);
        var contents = services.GetRequiredService<IContentService>();
        var types = services.GetRequiredService<IContentTypeService>();
        var home = Publish("Home", "appHostWebsite", Constants.System.Root, "website-home-marker", cards: true);
        var child = Publish("Overview", "webPage", home.Id, "overview-marker", cards: false);
        var restricted = Publish("Private notes", "webPage", home.Id, "private-marker", cards: false);
        var role = new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "Readers" };
        Assert.True(services.GetRequiredService<IPublicAccessService>().Save(new PublicAccessEntry(restricted, child, child, [role])).Success);
        await site.WaitForPublishedAsync(restricted.Key);
        using var client = site.CreateClient();
        var html = await client.GetStringAsync("/portal/", cancellation);
        Assert.Contains("website-home-marker", html);
        Assert.Contains("class=\"app-cards\"", html);
        Assert.Contains("href=\"/portal/overview/\"", html);
        Assert.Contains("Overview", html);
        Assert.DoesNotContain("Private notes", html);
        var css = await client.GetStringAsync("/portal/App_Plugins/Pages/page-cards.css", cancellation);
        Assert.Contains(".app-cards > .app-card", css);
        var overview = await client.GetStringAsync("/portal/overview/", cancellation);
        Assert.Contains("overview-marker", overview);
        Assert.DoesNotContain("class=\"app-cards\"", overview);

        IContent Publish(string name, string alias, int parent, string marker, bool cards)
        {
            var page = contents.Create(name, parent, alias);
            page.TemplateId = types.Get(alias)!.DefaultTemplate!.Id;
            page.SetCultureName(name, "en");
            var blocks = new AppBlockValues();
            blocks.Place(blocks.Add(BlockDefinitionKeys.HtmlAlias, new { html = $"<p>{marker}</p>" }));
            if (cards) blocks.Place(blocks.Add(ChildPageLinksBlock.ElementKey));
            page.SetValue("applicationBlocks", blocks.ToJson(), "en");
#pragma warning disable CS0618
            Assert.True(contents.Save(page).Success);
            Assert.True(contents.Publish(page, ["en"]).Success);
#pragma warning restore CS0618
            return page;
        }
    }
}
