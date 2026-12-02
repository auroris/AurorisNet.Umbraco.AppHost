using System.Reflection;
using AurorisNet.AppBlocks.Setup;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Navigation;
using UmbracoAppHost.Website;

namespace UmbracoAppHost.Themes;

/// <summary>A theme's layouts, stylesheets, optional embedded library assembly and backoffice login branding.</summary>
public sealed record SiteTheme(
    string Alias,
    string PageLayout,
    string SignInLayout,
    string? PrintStylesheet = null,
    Assembly? Assembly = null,
    string? Stylesheet = null,
    LoginBranding? Login = null)
{
    public string LayoutFor(bool signedIn) => signedIn ? PageLayout : SignInLayout;
}

/// <summary>Registration helpers for <see cref="SiteTheme"/>.</summary>
public static class SiteThemeExtensions
{
    /// <summary>
    /// Registers <paramref name="theme"/>, its embedded <see cref="ThemeLibrary"/> (when <see cref="SiteTheme.Assembly"/>
    /// embeds <c>Views/</c> or <c>uSync/</c>), its <see cref="PackageDefinitions"/> (when it embeds <c>Schema/</c>), and its
    /// backoffice <see cref="LoginBranding"/> when provided.
    /// </summary>
    public static IUmbracoBuilder AddSiteTheme(this IUmbracoBuilder builder, SiteTheme theme)
    {
        builder.Services.AddSiteTheme(builder.Config, theme);
        return builder;
    }

    /// <inheritdoc cref="AddSiteTheme(IUmbracoBuilder, SiteTheme)"/>
    public static IServiceCollection AddSiteTheme(this IServiceCollection services, IConfiguration configuration, SiteTheme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        services.AddSingleton(theme);
        if (theme.Assembly is { } assembly)
        {
            if (ThemeLibrary.HasEmbeddedContent(assembly)
                && !services.Any(d => d.ServiceType == typeof(ThemeLibrary) && d.ImplementationInstance is ThemeLibrary existing && existing.Assembly == assembly))
                services.AddSingleton(new ThemeLibrary(assembly));

            if (ThemeLibrary.HasEmbeddedDirectory(assembly, "Schema")
                && !services.Any(d => d.ServiceType == typeof(PackageDefinitions) && d.ImplementationInstance is PackageDefinitions existing && existing.Assembly == assembly))
                services.AddSingleton(new PackageDefinitions(assembly));
        }
        if (theme.Login is { } login)
            services.AddLoginScreen(configuration, login);
        return services;
    }
}

/// <summary>
/// Resolves the explicit theme on a site root. Register another <see cref="SiteTheme"/> in DI to add a
/// theme without adding a root document type. The site template selects the presentation family.
/// </summary>
public sealed class SiteThemeCatalog
{
    public static readonly SiteTheme Application = new("application", "AppMaster.cshtml", "AppSignIn.cshtml", "/App_Plugins/PaperReports/application-print.css");
    public static readonly SiteTheme Website = new("website", "WebsiteLayout.cshtml", "WebsiteSignIn.cshtml", "/App_Plugins/PaperReports/website-print.css");
    private readonly Dictionary<string, SiteTheme> _themes = new(StringComparer.OrdinalIgnoreCase) {
        [Application.Alias] = Application, [Website.Alias] = Website,
    };

    public SiteThemeCatalog(IEnumerable<SiteTheme> themes)
    {
        foreach (var theme in themes)
            _themes[theme.Alias] = theme;
    }

    public SiteTheme Resolve(IPublishedContent root) => Resolve(root.Value<string>("theme"), root.ContentType.Alias);

    public async Task<SiteTheme> ResolveForAsync(IPublishedContent page, IDocumentNavigationQueryService navigation,
        IPublishedContentStatusFilteringService published, ITemplateService templates, SiteTheme? defaultTheme = null)
    {
        var site = page.SiteRoot(navigation, published);
        var alias = SiteContent.Text(site, "theme");
        // The site's template is read only when neither an explicit theme nor the view's default decides.
        var template = Find(alias) is null && defaultTheme is null && site.TemplateId is { } templateId ? (await templates.GetAsync(templateId))?.Alias : null;
        return Resolve(alias, site.ContentType.Alias, defaultTheme, template);
    }

    /// <summary>
    /// A registered explicit choice wins, then the view's own default (Website home and Application site pass
    /// theirs), then the Application site template on the root, then the website default.
    /// </summary>
    public SiteTheme Resolve(string? alias, string rootType, SiteTheme? defaultTheme, string? siteTemplate) =>
        Find(alias) ?? (defaultTheme is not null ? Find(defaultTheme.Alias) ?? defaultTheme
            : siteTemplate == "ApplicationSite" ? _themes[Application.Alias] : Resolve(null, rootType));

    public SiteTheme Resolve(string? alias, string rootType) =>
        Find(alias) ?? _themes[Website.Alias];

    private SiteTheme? Find(string? alias) => alias is not null && _themes.TryGetValue(alias.Trim(), out var selected) ? selected : null;
}
