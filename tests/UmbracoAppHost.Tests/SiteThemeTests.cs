using Microsoft.Extensions.DependencyInjection;
using UmbracoAppHost.Themes;
using UmbracoAppHost.WebsiteTheme;

namespace UmbracoAppHost.Tests;

public sealed class SiteThemeTests
{
    private static readonly SiteTheme Website = new("website", "site", "signin") { SiteTemplates = ["WebsiteHome"], IsDefault = true };
    private static readonly SiteTheme Application = new("application", "app", "signin") { SiteTemplates = ["ApplicationSite"] };

    [Theory]
    [InlineData(null, "customSite", "website")]
    [InlineData("", "appHostWebsite", "website")]
    [InlineData("website", "customSite", "website")]
    [InlineData(" Application ", "appHostWebsite", "application")]
    [InlineData("removed-theme", "customSite", "website")]
    public void Explicit_choice_overrides_the_website_default_regardless_of_root_type(string? alias, string rootType, string expected)
    {
        Assert.Equal(expected, new SiteThemeCatalog([Website, Application]).Resolve(alias, rootType).Alias);
    }

    // ResolveForAsync reads the site's theme and template, then decides as these cases do.
    [Theory]
    [InlineData(null, "appHostWebsite", null, "ApplicationSite", "application")]
    [InlineData(null, "appHostWebsite", null, "WebsiteHome", "website")]
    [InlineData(null, "customSite", null, null, "website")]
    [InlineData(null, "appHostWebsite", "application", "WebsiteHome", "application")]
    [InlineData(null, "customSite", "website", "ApplicationSite", "website")]
    [InlineData("website", "appHostWebsite", "application", "ApplicationSite", "website")]
    [InlineData(" Application ", "appHostWebsite", "website", null, "application")]
    [InlineData("removed-theme", "appHostWebsite", "website", "ApplicationSite", "website")]
    [InlineData("removed-theme", "appHostWebsite", null, "ApplicationSite", "application")]
    public void A_site_takes_its_explicit_theme_then_the_view_default_then_its_template_then_the_website_default(
        string? alias, string rootType, string? viewDefault, string? siteTemplate, string expected)
    {
        var fallback = viewDefault switch { "application" => Application, "website" => Website, _ => null };
        Assert.Equal(expected, new SiteThemeCatalog([Website, Application]).Resolve(alias, rootType, fallback, siteTemplate).Alias);
    }

    [Fact]
    public void A_site_can_register_an_alias_replacement_before_the_plugin_composer()
    {
        var plugin = new WebsiteThemePlugin();
        var replacement = new SiteTheme("website", "Department.cshtml", "DepartmentSignIn.cshtml");
        var services = new ServiceCollection();
        services.AddSingleton(replacement);
        services.AddSingleton(new AppHostPluginRegistration(plugin));
        services.AddSingleton(Website with { Assembly = plugin.GetType().Assembly });
        using var provider = services.BuildServiceProvider();
        var catalog = SiteThemeCatalog.Create(provider);
        Assert.Same(replacement, catalog.Resolve(null, "customSite", null, "WebsiteHome"));
        Assert.Same(replacement, catalog.Resolve(null, "customSite"));
    }

    [Fact]
    public void An_unmatched_site_template_uses_the_only_effective_theme()
    {
        var replacement = Application with { PageLayout = "Department.cshtml" };
        var catalog = new SiteThemeCatalog([Application, replacement]);
        Assert.Same(replacement, catalog.Resolve(null, "appHostWebsite", null, "WebsiteHome"));
    }

    [Fact]
    public void An_unmatched_site_template_requires_a_default_when_multiple_themes_are_installed()
    {
        var catalog = new SiteThemeCatalog([Application, new SiteTheme("department", "page", "sign-in")]);
        Assert.Throws<InvalidOperationException>(() => catalog.Resolve(null, "appHostWebsite", null, "WebsiteHome"));
    }

    [Fact]
    public void A_view_default_uses_a_registered_replacement_of_that_theme()
    {
        var replacement = new SiteTheme("website", "Department.cshtml", "DepartmentSignIn.cshtml");
        Assert.Same(replacement, new SiteThemeCatalog([replacement]).Resolve(null, "customSite", Website, "ApplicationSite"));
    }

    [Fact]
    public void A_registered_theme_needs_no_new_document_type()
    {
        var theme = new SiteTheme("department", "Department.cshtml", "DepartmentSignIn.cshtml");
        var themes = new SiteThemeCatalog([theme]);
        foreach (var type in new[] { "customSite", "appHostWebsite" })
        {
            var selected = themes.Resolve("department", type);
            Assert.Same(theme, selected);
            Assert.Equal("Department.cshtml", selected.LayoutFor(true));
            Assert.Equal("DepartmentSignIn.cshtml", selected.LayoutFor(false));
        }
    }
}
