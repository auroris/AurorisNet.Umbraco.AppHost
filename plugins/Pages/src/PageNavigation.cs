using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Community.UmbNav.Core.Models;
using AurorisNet.AppBlocks.Documents.PaperReports;
using AurorisNet.AppBlocks.Blocks;
using System.Text.Json;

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
            var menu = node.Value<IEnumerable<UmbNavItem>>(propertyAlias)?.ToArray();
            if (menu is { Length: > 0 }) return menu;
            // An authored menu can convert to no visible entries. It still takes precedence over an ancestor.
            if (HasAuthoredMenu(node.GetProperty(propertyAlias)?.GetSourceValue())) return [];
        }
        return null;
    }

    public static bool HasAuthoredMenu(object? source)
    {
        if (string.IsNullOrWhiteSpace(source?.ToString())) return false;
        try
        {
            using var json = JsonDocument.Parse(source.ToString()!);
            return json.RootElement.ValueKind == JsonValueKind.Array && json.RootElement.GetArrayLength() > 0;
        }
        // An invalid local value must not accidentally reveal another owner's menu either.
        catch (JsonException) { return true; }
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
