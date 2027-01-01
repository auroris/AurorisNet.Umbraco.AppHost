using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Web;
using Umbraco.Extensions;

namespace UmbracoAppHost.Website;

/// <summary>
/// Answers an unknown address with the site's own "Page not found" in the site's theme. A page chosen in Umbraco's
/// <c>Content:Error404Collection</c> comes first. An address without a language, such as an old bookmark, gets every language.
/// </summary>
internal sealed class NotFoundPage(IContentLastChanceFinder configured, IUmbracoContextAccessor contexts, IDocumentNavigationQueryService navigation) : IContentLastChanceFinder
{
    internal const string TemplateAlias = "SiteNotFound";

    public async Task<bool> TryFindContent(IPublishedRequestBuilder request)
    {
        if (await configured.TryFindContent(request)) return true;
        if (!contexts.TryGetUmbracoContext(out var context) || context.Content is not { } content) return false;
        var site = request.Domain is { } domain ? content.GetById(domain.ContentId)
            : navigation.TryGetRootKeys(out var roots) ? roots.Select(key => content.GetById(key)).FirstOrDefault(page => page is not null && SiteContent.IsSite(page)) : null;
        if (site is null) return false;
        request.SetPublishedContent(site).SetIs404();
        if (await request.TrySetTemplateAsync(TemplateAlias)) return true;
        request.SetPublishedContent(null);
        return false;
    }
}
