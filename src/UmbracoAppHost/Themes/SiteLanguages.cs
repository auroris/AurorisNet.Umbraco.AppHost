using System.Globalization;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Extensions;

namespace UmbracoAppHost.Website;

/// <summary>Another language of a page: its address and the language's own name.</summary>
public sealed record SiteLanguage(string Culture, string Name, string Url);

/// <summary>A page's other languages, for a theme's language links, and the language its content is really in.</summary>
public sealed class SiteLanguages(ILanguageService languages, AurorisNet.Umbraco.CultureFallback.CultureFallback fallback, IHttpContextAccessor http, IDocumentPublishStatusQueryService status)
{
    /// <summary>
    /// The page in each other language that has an address for it. <paramref name="keep"/> names the query values that say what
    /// the page shows, such as a record's <c>id</c>, and stay in the address.
    /// </summary>
    public async Task<IReadOnlyList<SiteLanguage>> OthersAsync(IPublishedContent page, params IReadOnlyCollection<string> keep)
    {
        if (page.GetCultureFromDomains() is not { } current) return [];
        var query = http.HttpContext?.Request.Query;
        var kept = query is null ? [] : keep.Where(name => query[name].Count == 1).Select(name => KeyValuePair.Create<string, string?>(name, query[name].ToString())).ToArray();
        var found = new List<SiteLanguage>();
        foreach (var language in await languages.GetAllAsync())
        {
            var culture = language.IsoCode;
            if (Same(culture, current) || !page.Cultures.ContainsKey(culture) && !fallback.CanServe(page.Key, culture)) continue;
            if (page.Url(culture) is { Length: > 0 } url && url != "#")
                found.Add(new(culture, CultureInfo.GetCultureInfo(culture).NativeName, Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(url, kept)));
        }
        return found;
    }

    /// <summary>
    /// The language of a page that is shown at an address of a language it was not published in, or null when it is in the
    /// address's own language. The theme marks the content with it, so that a screen reader pronounces it right.
    /// </summary>
    public string? ServedFrom(IPublishedContent page)
    {
        if (!page.ContentType.VariesByCulture() || page.GetCultureFromDomains() is not { } current) return null;
        var source = fallback.Chain(current).FirstOrDefault(culture => status.IsPublished(page.Key, culture));
        return source is null || Same(source, current) ? null : source;
    }

    private static bool Same(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);
}
