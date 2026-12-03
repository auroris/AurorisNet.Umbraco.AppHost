using AurorisNet.AppBlocks.Blocks;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Pages.Tests;

[Collection("Pages sites")]
public sealed class AuthoredSignInPageTests
{
    [Fact]
    public async Task Pages_renders_only_public_content_from_the_site_sign_in_picker()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(AuthoredSignInPageTests).Assembly,
            FirstBootGroup = "Settings",
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            TestLoginRoute = false,
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        // A Pages-only site can compile the standard Umbraco grid partials without the preview package.
        var razor = services.GetRequiredService<IRazorViewEngine>();
        foreach (var partial in new[] { "default", "areas", "area", "items" })
            Assert.True(razor.GetView(null, $"~/Views/Partials/blockgrid/{partial}.cshtml", isMainPage: false).Success, partial);
        Assert.Null(services.GetService<IMemberBackOfficeLink>());
        Assert.Equal(typeof(AuthoredSignInPageViewComponent), services.GetRequiredService<SignInComponent>().ComponentType);
        var templates = services.GetRequiredService<ITemplateService>();
        const string view = "@inherits UmbracoViewPage\n<p>sign-in-shell</p>\n@await UmbracoAppHost.Themes.SignInComponent.RenderAsync(Component, Context, Model)";
        Assert.True((await templates.CreateAsync("Picked page", "PickedPage", view, Constants.Security.SuperUserKey)).Success);
        var template = (await templates.GetAsync("PickedPage"))!;
        var types = services.GetRequiredService<IContentTypeService>();
        var rootType = new ContentType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root)
        {
            Alias = "pickerHost", Name = "Picker host", AllowedAsRoot = true, Variations = ContentVariation.Culture,
            AllowedTemplates = [template],
        };
        rootType.SetDefaultTemplate(template);
        rootType.AddContentType(types.Get("sitePresentation")!);
        Assert.True((await types.CreateAsync(rootType, Constants.Security.SuperUserKey)).Success);
        var content = services.GetRequiredService<IContentService>();
#pragma warning disable CS0618
        void Publish(IContent node)
        {
            Assert.True(content.Save(node).Success);
            Assert.True(content.Publish(node, ["en"]).Success);
        }
        var root = content.Create("Root", Constants.System.Root, rootType.Alias);
        root.TemplateId = template.Id;
        root.SetCultureName("Root", "en");
        Publish(root);
        var picked = content.Create("Picked", root.Id, "webPage");
        picked.SetCultureName("Picked", "en");
        var blocks = new AppBlockValues();
        blocks.Place(blocks.Add(BlockDefinitionKeys.HtmlAlias, new { html = "<p>picked-page-marker</p>" }));
        picked.SetValue("applicationBlocks", blocks.ToJson(), "en");
        Publish(picked);
        root.SetValue("signInPage", "umb://document/" + picked.Key.ToString("N"));
        Publish(root);
#pragma warning restore CS0618
        await site.WaitForPublishedAsync(picked.Key);
        using var client = site.CreateClient();
        var publicBody = await client.GetStringAsync("/", cancellation);
        Assert.Contains("sign-in-shell", publicBody);
        Assert.Contains("picked-page-marker", publicBody);

        var access = services.GetRequiredService<IPublicAccessService>();
        Assert.True(access.Save(new PublicAccessEntry(picked, root, root, [
            new PublicAccessRule { RuleType = Constants.Conventions.PublicAccess.MemberUsernameRuleType, RuleValue = "private-member" },
        ])).Success);
        var restrictedBody = await client.GetStringAsync("/", cancellation);
        Assert.Contains("sign-in-shell", restrictedBody);
        Assert.DoesNotContain("picked-page-marker", restrictedBody);
    }
}
