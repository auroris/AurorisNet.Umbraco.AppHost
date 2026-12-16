using AurorisNet.AppBlocks.Blocks;
using AurorisNet.AppBlocks.Documents.PaperReports;
using AurorisNet.Umbraco.CultureFallback;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Community.UmbNav.Core.Models;

namespace UmbracoAppHost.Website;

public static class PageNavigation
{
    /// <summary>The page's <c>link</c> text when <see cref="PageDestination.Safe"/> accepts it, otherwise the page's own URL.</summary>
    public static string NavigationUrl(this IPublishedContent page) => PageDestination.Safe(SiteContent.Text(page, "link")) ?? page.Url();

    /// <summary>Child candidates in menu order. Renderers apply the current visitor's access with <see cref="NavigationPagesAsync"/>.</summary>
    public static IEnumerable<IPublishedContent> VisibleChildren(this IPublishedContent page,
        IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published)
        => page.Children(navigation, published).Where(IsNavigationPage)
            .OrderBy(node => node.SortOrder);

    private static bool IsNavigationPage(IPublishedContent page) => page.IsVisible() && page.ContentType.Alias != PaperReportDefinition.Alias;

    /// <summary>Generated links in the supplied order, using Umbraco visibility and the host's page admission rules for this request.</summary>
    public static async Task<IReadOnlyList<IPublishedContent>> NavigationPagesAsync(this AppPageAccess access, IEnumerable<IPublishedContent> candidates)
    {
        var pages = new List<IPublishedContent>();
        foreach (var page in candidates)
            if (IsNavigationPage(page) && (access.IsOpen(page) || await access.UserAsync(page) is not null))
                pages.Add(page);
        return pages;
    }

    /// <summary>
    /// Select the nearest authored menu before visitor filtering. Empty lists inherit; a menu whose entries are
    /// hidden from this visitor stays empty and must not expose a different ancestor's menu.
    /// </summary>
    public static IReadOnlyList<UmbNavItem>? NavigationMenu(this IPublishedContent page,
        IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published)
        => NavigationMenu(page, navigation, published, "topNavigationMenu");

    public static IReadOnlyList<UmbNavItem>? NavigationMenu(this IPublishedContent page,
        IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published, string propertyAlias)
    {
        foreach (var node in page.AncestorsOrSelf(navigation, published).OrderByDescending(node => node.Level))
        {
            // UmbNav warns on both missing values and valid empty arrays. Only convert the selected menu.
            if (node.GetProperty(propertyAlias) is not { } property || !HasAuthoredMenu(MenuSource(property))) continue;
            // An authored menu still takes precedence when none of its entries are visible to this visitor.
            return node.Value<IEnumerable<UmbNavItem>>(propertyAlias)?.ToArray() ?? [];
        }
        return null;
    }

    private static object? MenuSource(IPublishedProperty property)
    {
        if (property.HasValue()) return property.GetSourceValue();
        // A missing translation can use the same page's fallback language. An explicit [] inherits from the parent.
        var languages = StaticServiceProvider.Instance.GetRequiredService<LanguageFallbacks>();
        foreach (var culture in languages.Chain().Skip(1))
            if (property.HasValue(culture)) return property.GetSourceValue(culture);
        return null;
    }

    public static bool HasAuthoredMenu(object? source)
    {
        // Leave parsing (including legacy formats and diagnostics for malformed data) to UmbNav.
        var value = (source?.ToString()).AsSpan().Trim();
        if (value.IsEmpty || value is "null") return false;
        return value is not ['[', .. var items, ']'] || !items.IsWhiteSpace();
    }

    public static IReadOnlyList<SiteNavigationItem> LocalNavigation(this IPublishedContent page,
        IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published)
    {
        var entries = new List<SiteNavigationItem>();
        var parent = page.Parent<IPublishedContent>(navigation, published);
        if (SiteContent.IsSite(page) || parent is null)
        {
            entries.Add(new(page, "self"));
            entries.AddRange(page.VisibleChildren(navigation, published).Select(node => new SiteNavigationItem(node, "child")));
            var group = SiteContent.Text(page, "group");
            if (parent is not null)
                entries.AddRange(parent.VisibleChildren(navigation, published)
                    .Where(node => node.Key != page.Key && (group is null || string.Equals(SiteContent.Text(node, "group"), group, StringComparison.OrdinalIgnoreCase)))
                    .Select(node => new SiteNavigationItem(node, "sibling")));
        }
        else
        {
            entries.Add(new(parent, "parent"));
            foreach (var sibling in parent.VisibleChildren(navigation, published))
            {
                entries.Add(new(sibling, sibling.Key == page.Key ? "self" : "sibling"));
                if (sibling.Key == page.Key)
                    entries.AddRange(page.VisibleChildren(navigation, published).Select(node => new SiteNavigationItem(node, "child")));
            }
        }
        return entries;
    }
}
