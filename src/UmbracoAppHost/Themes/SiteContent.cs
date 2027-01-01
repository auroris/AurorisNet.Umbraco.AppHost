using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PropertyEditors.ValueConverters;
using Umbraco.Cms.Core.Services.Navigation;

namespace UmbracoAppHost.Website;

/// <summary>The site containing a page, and the labels shared by its menus and layouts.</summary>
public static class SiteContent
{
    public static bool IsWebsite(IPublishedContent page) => page.HasProperty("siteTitle");
    public static bool IsSite(IPublishedContent page) => IsWebsite(page) || page.HasProperty("theme");

    public static IPublishedContent SiteRoot(this IPublishedContent page, IDocumentNavigationQueryService navigation,
        IPublishedContentStatusFilteringService published)
        => FindSite(page.AncestorsOrSelf(navigation, published));

    public static IPublishedContent FindSite(IEnumerable<IPublishedContent> ancestorsAndSelf)
    {
        var branch = ancestorsAndSelf.OrderByDescending(node => node.Level).ToArray();
        return branch.FirstOrDefault(IsSite) ?? branch.Last();
    }

    public static string PageTitle(this IPublishedContent page) => Text(page, "title") ?? page.Name;
    public static string NavigationTitle(this IPublishedContent page) => Text(page, "siteTitle") ?? page.PageTitle();
    /// <summary>The address of the site's graphic, from the page or its nearest ancestor that has one.</summary>
    public static string? BadgeUrl(this IPublishedContent page, PathString pathBase)
    {
        var source = page.Value<ImageCropperValue>("badge", fallback: Fallback.ToAncestors)?.Src;
        // An uploaded picture's address already includes the site's path. Older saved badges can start at /media.
        return source is { Length: > 0 } && source.StartsWith('/') && !source.StartsWith("//") && !new PathString(source).StartsWithSegments(pathBase)
            ? pathBase + source : source;
    }

    public static string? Text(IPublishedContent page, string alias)
        => page.Value<string>(alias) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
}
