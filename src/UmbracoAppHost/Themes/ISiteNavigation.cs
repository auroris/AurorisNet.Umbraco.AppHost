using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services.Navigation;

namespace UmbracoAppHost.Website;

public sealed record SiteMenuEntry(string Label, string? Url, string? Target, bool SignsOut, IReadOnlyList<SiteMenuEntry> Children);
public sealed record SiteNavigationItem(IPublishedContent Page, string Relation);

/// <summary>Page navigation available to layouts even when the site's Pages plugin is absent.</summary>
public interface ISiteNavigation
{
    /// <summary>Null selects generated navigation. An empty list is an authored menu hidden for this visitor.</summary>
    Task<IReadOnlyList<SiteMenuEntry>?> BuildAuthoredAsync(IPublishedContent page, IDocumentNavigationQueryService navigation,
        IPublishedContentStatusFilteringService published, string propertyAlias = "topNavigationMenu");
    IEnumerable<IPublishedContent> Children(IPublishedContent page);
    IReadOnlyList<SiteNavigationItem> Local(IPublishedContent page);
    Task<IReadOnlyList<IPublishedContent>> VisibleAsync(IEnumerable<IPublishedContent> candidates);
    string Url(IPublishedContent page);
}

internal sealed class EmptySiteNavigation : ISiteNavigation
{
    public Task<IReadOnlyList<SiteMenuEntry>?> BuildAuthoredAsync(IPublishedContent page, IDocumentNavigationQueryService navigation,
        IPublishedContentStatusFilteringService published, string propertyAlias) => Task.FromResult<IReadOnlyList<SiteMenuEntry>?>(null);
    public IEnumerable<IPublishedContent> Children(IPublishedContent page) => [];
    public IReadOnlyList<SiteNavigationItem> Local(IPublishedContent page) => [];
    public Task<IReadOnlyList<IPublishedContent>> VisibleAsync(IEnumerable<IPublishedContent> candidates) => Task.FromResult<IReadOnlyList<IPublishedContent>>([]);
    public string Url(IPublishedContent page) => page.Url();
}
