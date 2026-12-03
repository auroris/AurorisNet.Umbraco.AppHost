using System.Text.Json;

namespace UmbracoAppHost;

/// <summary>A block offered to page grids. The grid owner chooses where page content and form fields can be placed.</summary>
public sealed record PageGridBlock(string ElementType, bool FormField = false)
{
    /// <summary>Native editor settings for a new block. Pages supplies its group and placement in each grid.</summary>
    public JsonElement? GridConfiguration { get; init => field = value?.Clone(); }
}
