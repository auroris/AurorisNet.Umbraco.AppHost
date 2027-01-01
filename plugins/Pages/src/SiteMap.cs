using System.Xml.Linq;
using AurorisNet.AppBlocks.Blocks;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Cms.Core.Web;

namespace UmbracoAppHost.Website;

/// <summary>One address in the site map.</summary>
public sealed record SiteMapEntry(string Url, DateTime? Modified = null);

/// <summary>Leaves pages out of <c>/sitemap.xml</c>, or adds addresses that are not pages, such as an application's records.</summary>
public interface ISiteMapContributor
{
    bool Includes(IPublishedContent page) => true;

    /// <summary>More addresses of this page in this language; <paramref name="url"/> is the page's own.</summary>
    Task<IReadOnlyList<SiteMapEntry>> EntriesAsync(IPublishedContent page, string? culture, string url, CancellationToken cancellation)
        => Task.FromResult<IReadOnlyList<SiteMapEntry>>([]);
}

/// <summary>
/// Lists every public page in each language it is published in. A page that needs a sign-in, leads elsewhere or is the site's
/// sign-in page stays out. A site's own <c>/sitemap.xml</c> route or file comes first.
/// </summary>
public sealed class SiteMapController(IUmbracoContextFactory contexts, IDocumentNavigationQueryService navigation, IPublishedUrlProvider urls,
    AppPageAccess access, PageDestination destinations, ITemplateService templates, IEnumerable<ISiteMapContributor> contributors) : Controller
{
    // These show a visitor the sign-in form, whatever page they are on.
    private static readonly string[] ApplicationTemplates = ["AppBlocks", "AppMemberPage", "ReportPage"];
    private static readonly XNamespace Schema = "http://www.sitemaps.org/schemas/sitemap/0.9";

    [HttpGet("/sitemap.xml", Order = int.MaxValue), HttpHead("/sitemap.xml", Order = int.MaxValue)]
    public async Task<IActionResult> Get(CancellationToken cancellation)
    {
        using var reference = contexts.EnsureUmbracoContext();
        var root = new Uri($"{Request.Scheme}://{Request.Host}{Request.PathBase}/");
        var applications = (await templates.GetAllAsync(ApplicationTemplates)).Select(template => template.Id).ToHashSet();
        var entries = new Dictionary<string, SiteMapEntry>(StringComparer.Ordinal);
        if (reference.UmbracoContext.Content is { } content && navigation.TryGetRootKeys(out var roots))
        {
            var pending = new Stack<Guid>(roots.Reverse());
            var signInPages = new HashSet<Guid>();
            while (pending.TryPop(out var key))
            {
                if (content.GetById(key) is not { } page) continue;
                if (navigation.TryGetChildrenKeys(key, out var children)) foreach (var child in children.Reverse()) pending.Push(child);
                if (page.Value<IPublishedContent>("signInPage") is { } signIn) signInPages.Add(signIn.Key);
                if (page.TemplateId is not { } template || template <= 0 || applications.Contains(template) || signInPages.Contains(key) || !access.IsOpen(page) || contributors.Any(contributor => !contributor.Includes(page))) continue;
                foreach (var version in page.Cultures.Values)
                {
                    var culture = version.Culture is { Length: > 0 } named ? named : null;
                    if (destinations.Url(page, culture) is not null || urls.GetUrl(page, UrlMode.Absolute, culture, root) is not { Length: > 1 } url) continue;
                    entries.TryAdd(url, new(url, version.Date));
                    foreach (var contributor in contributors)
                        foreach (var entry in await contributor.EntriesAsync(page, culture, url, cancellation)) entries.TryAdd(entry.Url, entry);
                }
            }
        }
        var document = new XElement(Schema + "urlset", entries.Values.Select(entry => new XElement(Schema + "url", new XElement(Schema + "loc", entry.Url),
            entry.Modified is { } modified ? new XElement(Schema + "lastmod", modified.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'")) : null)));
        return Content("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + document.ToString(SaveOptions.DisableFormatting), "text/xml; charset=utf-8");
    }
}
