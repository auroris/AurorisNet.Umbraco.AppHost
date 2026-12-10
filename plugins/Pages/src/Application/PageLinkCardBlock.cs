using System.Text.Json;
using AurorisNet.AppBlocks.Blocks;

namespace UmbracoAppHost.Application;

/// <summary>Built-in block that renders one card linking to a chosen page, in the child-page cards' look.</summary>
public sealed class PageLinkCardBlock : IAppBlockPlugin
{
    public const string BlockAlias = "appPageLinkCard";
    public static readonly Guid ElementKey = new("3d7f0b52-8c1e-4a9d-b6f3-2e5a9c1d7f84");
    public const string QueryProblem = "Enter the query string as name=value pairs joined by &, without ? or #.";
    public string Alias => BlockAlias;
    public string ViewPath => "~/Views/Partials/ApplicationBlocks/PageLinkCard.cshtml";
    public bool RequiresUser => false;
    public bool VariesByData => true;
    public bool CanNestInForm => false;

    public void Validate(JsonElement block, List<string> errors)
    {
        var query = block.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Where(value => value.TryGetProperty("alias", out var alias) && alias.GetString() == "query")
                .Select(value => value.TryGetProperty("value", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null)
                .FirstOrDefault()
            : null;
        if (Pairs(query) is null) errors.Add(QueryProblem);
    }

    /// <summary>
    /// The block's query string as name and value pairs, which the link carries in order; empty without one, and null when it is
    /// not name=value pairs joined by &amp;, starts with ? or holds #.
    /// </summary>
    public static IReadOnlyList<KeyValuePair<string, string>>? Pairs(string? query)
    {
        query = query?.Trim();
        if (string.IsNullOrEmpty(query)) return [];
        if (query.StartsWith('?') || query.Contains('#')) return null;
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (var pair in query.Split('&'))
        {
            var parts = pair.Split('=', 2);
            if (parts[0].Trim().Length == 0) return null;
            pairs.Add(new(parts[0].Trim(), parts.Length > 1 ? parts[1].Trim() : ""));
        }
        return pairs;
    }
}
