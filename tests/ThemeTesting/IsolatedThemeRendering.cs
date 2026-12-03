using System.Net;
using System.Text.Json;
using AurorisNet.AppBlocks.Blocks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Themes;
using Xunit;

namespace UmbracoAppHost.ThemeTesting;

/// <summary>Boots the theme's own test executable, whose dependency graph includes a single theme.</summary>
public abstract class IsolatedThemeRendering
{
    protected async Task RenderAsync(string expectedAlias, string shell, string signInShell, bool registerSignIn = false,
        bool withWebsiteContent = false, Action<string, bool>? verifyLayout = null)
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = GetType().Assembly,
            VirtualPath = "/portal",
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            TestLoginRoute = withWebsiteContent,
            ConfigureBuilder = builder =>
            {
                if (!registerSignIn) return;
                builder.Services.AddControllersWithViews().AddApplicationPart(typeof(ContractSignInViewComponent).Assembly);
                builder.Services.AddSingleton(new SignInComponent(typeof(ContractSignInViewComponent)));
            },
        }, cancellation);

        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var theme = Assert.Single(services.GetServices<SiteTheme>());
        Assert.Equal(expectedAlias, theme.Alias);
        Assert.False((await services.GetRequiredService<IPageVisitor>().GetAsync()).IsSignedIn);
        if (!registerSignIn) Assert.Null(services.GetService<SignInComponent>());

        var templates = services.GetRequiredService<ITemplateService>();
        var view = $$"""
            @inherits UmbracoViewPage
            @{
                Context.Items["CspNonce"] = "theme-test-nonce";
                if (Context.Request.Query.ContainsKey("denied")) { Context.Response.StatusCode = 403; }
                Layout = Context.Request.Query.ContainsKey("signin") ? "{{theme.SignInLayout}}" : "{{theme.PageLayout}}";
            }
            <p>theme-test-body</p>
            """;
        Assert.True((await templates.CreateAsync("Theme contract", "ThemeContract", view, Constants.Security.SuperUserKey)).Success);
        var template = await templates.GetAsync("ThemeContract");
        Assert.NotNull(template);
        var types = services.GetRequiredService<IContentTypeService>();
        var pageType = new ContentType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root)
        {
            Alias = "themeContractPage", Name = "Theme contract page", AllowedAsRoot = true,
            AllowedTemplates = [template],
        };
        pageType.SetDefaultTemplate(template);
        if (withWebsiteContent)
        {
            var dataTypes = services.GetRequiredService<IDataTypeService>();
            var cropper = (await dataTypes.GetByEditorAliasAsync(Constants.PropertyEditors.Aliases.ImageCropper)).First();
            pageType.AddPropertyType(new PropertyType(services.GetRequiredService<IShortStringHelper>(), cropper) { Alias = "badge", Name = "Badge" });
            var text = (await dataTypes.GetByEditorAliasAsync("Umbraco.TextBox")).First();
            pageType.AddPropertyType(new PropertyType(services.GetRequiredService<IShortStringHelper>(), text) { Alias = "sidebarContent", Name = "Sidebar content" });
        }
        Assert.True((await types.CreateAsync(pageType, Constants.Security.SuperUserKey)).Success);
        var content = services.GetRequiredService<IContentService>();
#pragma warning disable CS0618
        var page = content.Create("Home", Constants.System.Root, pageType.Alias);
        var badgeUrl = site.PathBase + "/media/brand/badge.png";
        if (withWebsiteContent)
        {
            page.SetValue("badge", JsonSerializer.Serialize(new { src = badgeUrl }));
            page.SetValue("sidebarContent", "theme-test-sidebar");
        }
        page.TemplateId = template.Id;
        Assert.True(content.Save(page).Success);
        Assert.True(content.Publish(page, ["*"]).Success);
#pragma warning restore CS0618
        await site.WaitForPublishedAsync(page.Key);
        using var client = site.CreateClient();
        foreach (var (path, marker) in new[] { ("/", shell), ("/?signin=1", signInShell) })
        {
            using var response = await client.GetAsync(site.PathBase + path, cancellation);
            var html = await response.Content.ReadAsStringAsync(cancellation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"HTTP {(int)response.StatusCode}: {html}");
            Assert.Contains(marker, html);
            verifyLayout?.Invoke(html, path != "/");
            if (path == "/") Assert.Contains("theme-test-body", html);
            if (withWebsiteContent)
            {
                Assert.Contains($"src=\"{badgeUrl}\"", html);
                Assert.Matches("""<script\b(?=[^>]*src="/portal/dist/scripts/site\.js)(?=[^>]*nonce="theme-test-nonce")[^>]*>""", html);
                var editUrl = $"/portal/umbraco/section/content/workspace/document/edit/{page.Key}";
                if (path == "/")
                {
                    Assert.Contains("theme-test-sidebar", html);
                    Assert.Contains($"href=\"{editUrl}\"", html);
                }
                else
                {
                    Assert.DoesNotContain("theme-test-sidebar", html);
                    Assert.DoesNotContain(editUrl, html);
                    Assert.True(response.Headers.CacheControl?.NoStore);
                }
            }
            if (path != "/" && registerSignIn)
            {
                Assert.Contains("theme-sign-in-body", html);
                Assert.Contains("/theme-sign-in.css", html[..html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase)]);
            }
        }
        if (withWebsiteContent)
        {
            // A template can deny access while using its regular page layout to render the denial.
            var member = site.CreateMember("layout-member", "layout@example.invalid", "Layout member");
            using var memberClient = await site.SignInMemberAsync(member);
            using var denied = await memberClient.GetAsync(site.PathBase + "/?denied=1", cancellation);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.True(denied.Headers.CacheControl?.NoStore);
            Assert.DoesNotContain("theme-test-sidebar", await denied.Content.ReadAsStringAsync(cancellation));
        }
    }
}

public sealed class ContractSignInViewComponent(AppPageAssets assets) : ViewComponent
{
    public IViewComponentResult Invoke(IPublishedContent page)
    {
        assets.AddStylesheet("/theme-sign-in.css");
        return Content("theme-sign-in-body");
    }
}
