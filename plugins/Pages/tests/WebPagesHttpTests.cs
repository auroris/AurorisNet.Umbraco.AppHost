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
        // The web page has no look of its own, so it comes under the host's layout as the home page does.
        Assert.Contains("<main>", overview);

        // A page that chose a template of its own keeps it, and so does a request that names another template.
        Assert.True((await templates.CreateAsync("Own look", "OwnLook", "@inherits UmbracoViewPage\n<p>own-look-of-@(Model.Name)</p>", Constants.Security.SuperUserKey)).Success);
        var service = Publish("Service desk", "webPage", home.Id, "service-desk-marker", cards: false);
        service.TemplateId = (await templates.GetAsync("OwnLook"))!.Id;
#pragma warning disable CS0618
        Assert.True(contents.Save(service).Success);
        Assert.True(contents.Publish(service, ["en"]).Success);
#pragma warning restore CS0618
        await site.WaitForPublishedAsync(service.Key);
        var own = await client.GetStringAsync("/portal/service-desk/", cancellation);
        Assert.Contains("own-look-of-Service desk", own);
        Assert.DoesNotContain("<main>", own);
        var alternate = await client.GetStringAsync("/portal/overview/?altTemplate=OwnLook", cancellation);
        Assert.Contains("own-look-of-Overview", alternate);
        Assert.DoesNotContain("<main>", alternate);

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

    [Fact]
    public async Task A_page_link_card_links_to_its_page_with_its_label_description_and_query_for_whoever_may_open_it()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = GetType().Assembly, FirstBootGroup = "Settings", WaitForAdministratorRename = false,
            ConfigureBuilder = builder => builder.Services.AddSingleton(
                new SiteTheme("host", "TestPageLayout.cshtml", "SignIn.cshtml") { IsDefault = true }),
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var templates = services.GetRequiredService<ITemplateService>();
        Assert.True((await templates.CreateAsync("Test page layout", "TestPageLayout",
            "@inherits UmbracoViewPage\n<html><head></head><body><main>@RenderBody()</main></body></html>", Constants.Security.SuperUserKey)).Success);
        var contents = services.GetRequiredService<IContentService>();
        var types = services.GetRequiredService<IContentTypeService>();
        var home = Publish("Home", "appHostWebsite", Constants.System.Root, null);
        var transfer = Publish("Transfer", "webPage", home.Id, null);
        var restricted = Publish("Staff desk", "webPage", home.Id, null);
        var role = new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberRoleRuleType, RuleValue = "Staff" };
        Assert.True(services.GetRequiredService<IPublicAccessService>().Save(new PublicAccessEntry(restricted, home, home, [role])).Success);
        var cards = Publish("Cards", "webPage", home.Id, blocks =>
        {
            blocks.Place(blocks.Add(PageLinkCardBlock.ElementKey, new { page = DocumentUdi(transfer) }, columnSpan: 4));
            blocks.Place(blocks.Add(PageLinkCardBlock.ElementKey, new { page = DocumentUdi(transfer), label = "Move a position", description = "Transfer the authority", query = "action=transfer&step=1" }, columnSpan: 4));
            blocks.Place(blocks.Add(PageLinkCardBlock.ElementKey, new { page = DocumentUdi(restricted), label = "Staff only" }, columnSpan: 4));
        });
        await site.WaitForPublishedAsync(cards.Key);
        using var client = site.CreateClient();
        var html = await client.GetStringAsync("/cards/", cancellation);
        Assert.Contains("<div class=\"app-cards app-cards--single\"><div class=\"app-card\"><a href=\"/transfer/\"><span class=\"app-card-title\">Transfer</span></a></div></div>", html);
        Assert.Contains("<a href=\"/transfer/?action=transfer&amp;step=1\"><span class=\"app-card-title\">Move a position</span>", html);
        Assert.Contains("<span class=\"app-card-description\">Transfer the authority</span>", html);
        // A page this visitor cannot open has no card.
        Assert.DoesNotContain("Staff only", html);
        Assert.Contains(".app-cards.app-cards--single", await client.GetStringAsync("/App_Plugins/Pages/page-cards.css", cancellation));

        // Three cards to a row by default.
        var allowance = Assert.Single(services.GetServices<AurorisNet.AppBlocks.Setup.BlockGridAllowance>(),
            entry => entry.DataType == "Website: Page blocks" && entry.ElementType == PageLinkCardBlock.BlockAlias);
        Assert.Equal(4, allowance.ColumnSpan);
        Assert.Equal([4, 6, 12], allowance.ColumnSpanOptions!);

        static string DocumentUdi(IContent page) => Udi.Create(Constants.UdiEntityType.Document, page.Key).ToString();

        IContent Publish(string name, string alias, int parent, Action<AppBlockValues>? place)
        {
            var page = contents.Create(name, parent, alias);
            page.TemplateId = types.Get(alias)!.DefaultTemplate!.Id;
            page.SetCultureName(name, "en");
            var blocks = new AppBlockValues();
            if (place is null) blocks.Place(blocks.Add(BlockDefinitionKeys.HtmlAlias, new { html = $"<p>{name}</p>" }));
            else place(blocks);
            page.SetValue("applicationBlocks", blocks.ToJson(), "en");
#pragma warning disable CS0618
            Assert.True(contents.Save(page).Success);
            Assert.True(contents.Publish(page, ["en"]).Success);
#pragma warning restore CS0618
            return page;
        }
    }
}
