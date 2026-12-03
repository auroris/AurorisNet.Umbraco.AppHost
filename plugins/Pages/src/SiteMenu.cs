using System.Text.RegularExpressions;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services.Navigation;
using Umbraco.Community.UmbNav.Core.Extensions;
using Umbraco.Community.UmbNav.Core.Models;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Website;

/// <summary>
/// The authored navigation menu as the person looking at the page should see it. Labels and link
/// addresses may carry tokens: <c>{{user.name}}</c>, <c>{{user.username}}</c> and <c>{{user.email}}</c>
/// for the signed-in member, <c>{{user.profile}}</c> for the profile page
/// picked on the nearest Navigation Menu (members only), <c>{{user.backoffice}}</c> for the backoffice
/// (backoffice users only) and <c>{{user.signout}}</c> for the application's sign-out. An entry whose
/// label or address has a token with no value for this visitor is left out with its children, so
/// "Signed in as {{user.name}}" appears only to someone signed in. A token nobody knows stays as
/// typed, so a typo shows. UmbNav applies its own display settings to the member session.
/// </summary>
public sealed partial class SiteMenu(IPageVisitor visitors, IHttpContextAccessor http, AurorisNet.AppBlocks.Blocks.AppPageAccess access,
    Umbraco.Cms.Web.Common.Hosting.IBackOfficePathGenerator backOffice, IDocumentNavigationQueryService navigationQuery,
    IPublishedContentStatusFilteringService publication) : ISiteNavigation
{
    public IEnumerable<IPublishedContent> Children(IPublishedContent page) => page.VisibleChildren(navigationQuery, publication);
    public IReadOnlyList<SiteNavigationItem> Local(IPublishedContent page) => page.LocalNavigation(navigationQuery, publication);
    public Task<IReadOnlyList<IPublishedContent>> VisibleAsync(IEnumerable<IPublishedContent> candidates) => access.NavigationPagesAsync(candidates);
    public string Url(IPublishedContent page) => page.NavigationUrl();

    /// <summary>The page's menu for the current visitor; empty when the site has no authored menu.</summary>
    public async Task<IReadOnlyList<SiteMenuEntry>> BuildAsync(IPublishedContent page,
        IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published)
        => await BuildAuthoredAsync(page, navigation, published) ?? [];

    /// <summary>Null when the theme should generate its menu. An authored menu can have zero entries for this visitor.</summary>
    public Task<IReadOnlyList<SiteMenuEntry>?> BuildAuthoredAsync(IPublishedContent page,
        IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published)
        => BuildAuthoredAsync(page, navigation, published, "topNavigationMenu");

    public async Task<IReadOnlyList<SiteMenuEntry>?> BuildAuthoredAsync(IPublishedContent page,
        IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published, string propertyAlias)
    {
        var visitor = await visitors.GetAsync();
        var items = page.NavigationMenu(navigation, published, propertyAlias);
        if (items is null) return null;
        var pathBase = http.HttpContext?.Request.PathBase.Value ?? "";
        var signOut = visitor.IsSignedIn && visitor.SignOutPath is { } path ? pathBase + path : null;
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["user.name"] = visitor.Name,
            ["user.username"] = visitor.UserName,
            ["user.email"] = visitor.Email,
            ["user.profile"] = visitor.IsMember ? ProfileUrl(page, navigation, published) : null,
            ["user.backoffice"] = visitor.IsBackOfficeUser ? backOffice.BackOfficePath.TrimEnd('/') : null,
            ["user.signout"] = signOut,
        };
        return await BuildEntriesAsync(items, values, signOut);
    }

    /// <summary>The profile page the nearest Navigation Menu picked, in the page's culture; null without one.</summary>
    private static string? ProfileUrl(IPublishedContent page, IDocumentNavigationQueryService navigation, IPublishedContentStatusFilteringService published)
    {
        var profile = page.AncestorsOrSelf(navigation, published).OrderByDescending(node => node.Level)
            .Select(node => node.HasProperty("profilePage") ? node.Value<IPublishedContent>("profilePage") : null)
            .FirstOrDefault(picked => picked is not null);
        return profile?.Url() is { Length: > 0 } url && url != "#" ? url : null;
    }

    private async Task<IReadOnlyList<SiteMenuEntry>> BuildEntriesAsync(IEnumerable<UmbNavItem> items, IReadOnlyDictionary<string, string?> values, string? signOut)
    {
        var entries = new List<SiteMenuEntry>();
        foreach (var item in items)
        {
            if (string.Equals(item.ItemType?.ToString(), "Document", StringComparison.OrdinalIgnoreCase)
                && (item.Content is not IPublishedContent target || (!access.IsOpen(target) && await access.UserAsync(target) is null))) continue;
            if (Replace(item.Name, values) is not { } label) continue;
            string? url = null;
            // A Title groups children without linking; UmbNav answers "#" for an item without an address.
            if (!string.Equals(item.ItemType?.ToString(), "Title", StringComparison.OrdinalIgnoreCase))
            {
                if (Replace(item.Url(), values) is not { } address) continue;
                url = string.IsNullOrWhiteSpace(address) || address == "#" ? null : address;
            }
            var signsOut = url is not null && string.Equals(url, signOut, StringComparison.OrdinalIgnoreCase);
            entries.Add(new(label, url, url is null ? null : item.Target, signsOut, await BuildEntriesAsync(item.Children ?? [], values, signOut)));
        }
        return entries;
    }

    /// <summary>The text with its tokens replaced; null when a known token has no value for this visitor.</summary>
    public static string? Replace(string? text, IReadOnlyDictionary<string, string?> values)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var missing = false;
        var replaced = Token().Replace(text, match =>
        {
            if (!values.TryGetValue(match.Groups["name"].Value, out var value)) return match.Value;
            if (string.IsNullOrEmpty(value)) missing = true;
            return value ?? "";
        });
        return missing ? null : replaced;
    }

    [GeneratedRegex(@"\{\{\s*(?<name>[A-Za-z][A-Za-z0-9_.-]*)\s*\}\}")]
    private static partial Regex Token();
}
