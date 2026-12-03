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
    public IReadOnlyList<string> SiteTemplates { get; init; } = [];
    public bool IsDefault { get; init; }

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
        if (theme.Assembly is { } assembly) ThemeLibrary.Register(services, assembly);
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
    private readonly Dictionary<string, SiteTheme> _themes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _templateThemes = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _defaultAlias;

    /// <summary>The effective registration for each theme alias, including host replacements.</summary>
    public IReadOnlyCollection<SiteTheme> Themes => _themes.Values;

    internal static SiteThemeCatalog Create(IServiceProvider services)
    {
        var foundation = services.GetServices<AppHostPluginRegistration>().Select(registration => registration.Plugin.GetType().Assembly).ToHashSet();
        // Hosts may register their replacement before Umbraco discovers the bundled composers.
        var themes = services.GetServices<SiteTheme>().OrderBy(theme => theme.Assembly is not null && foundation.Contains(theme.Assembly) ? 0 : 1);
        return new SiteThemeCatalog(themes);
    }

    public SiteThemeCatalog(IEnumerable<SiteTheme> themes)
    {
        foreach (var theme in themes)
        {
            _themes[theme.Alias] = theme;
            if (theme.IsDefault) _defaultAlias = theme.Alias;
            foreach (var template in theme.SiteTemplates) _templateThemes[template] = theme.Alias;
        }
    }

    public SiteTheme Resolve(IPublishedContent root) => Resolve(root.Value<string>("theme"), root.ContentType.Alias);

    public async Task<SiteTheme> ResolveForAsync(IPublishedContent page, IDocumentNavigationQueryService navigation,
        IPublishedContentStatusFilteringService published, ITemplateService templates, SiteTheme? defaultTheme = null)
    {
        var site = page.SiteRoot(navigation, published);
        var alias = SiteContent.Text(site, "theme");
        var template = Find(alias) is null && defaultTheme is null && site.TemplateId is { } templateId
            ? (await templates.GetAsync(templateId))?.Alias : null;
        return Resolve(alias, site.ContentType.Alias, defaultTheme, template);
    }

    /// <summary>Uses the view's template as its default presentation while honouring an explicit site theme.</summary>
    public SiteTheme ResolveForTemplate(IPublishedContent page, IDocumentNavigationQueryService navigation,
        IPublishedContentStatusFilteringService published, string template)
    {
        var site = page.SiteRoot(navigation, published);
        return Resolve(SiteContent.Text(site, "theme"), site.ContentType.Alias, null, template);
    }

    public SiteTheme Resolve(string? alias, string rootType, SiteTheme? defaultTheme, string? siteTemplate)
        => Find(alias) ?? (defaultTheme is null ? null : Find(defaultTheme.Alias) ?? defaultTheme)
            ?? (siteTemplate is not null && _templateThemes.TryGetValue(siteTemplate, out var selected) ? Find(selected) : null)
            ?? Find(_defaultAlias) ?? (_themes.Count == 1 ? _themes.Values.Single() : null)
            ?? throw new InvalidOperationException($"No site theme is registered for root '{rootType}', template '{siteTemplate}' and theme '{alias}'.");

    public SiteTheme Resolve(string? alias, string rootType) => Resolve(alias, rootType, null, null);

    private SiteTheme? Find(string? alias) =>
        alias is not null && _themes.TryGetValue(alias.Trim(), out var selected) ? selected : null;
}
