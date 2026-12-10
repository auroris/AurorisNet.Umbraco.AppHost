using System.Text.Json;

namespace UmbracoAppHost;

/// <summary>A block offered to page grids. The grid owner chooses where page content and form fields can be placed.</summary>
public sealed record PageGridBlock(string ElementType, bool FormField = false)
{
    /// <summary>Native editor settings for a new block. Pages supplies its group and placement in each grid.</summary>
    public JsonElement? GridConfiguration { get; init => field = value?.Clone(); }

    /// <summary>The columns of a twelve-column page grid the block takes when placed.</summary>
    public int ColumnSpan { get; init; } = 12;

    /// <summary>The spans an editor can choose for the block, or null for any.</summary>
    public int[]? ColumnSpanOptions { get; init; }
}
