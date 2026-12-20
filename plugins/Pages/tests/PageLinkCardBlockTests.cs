using System.Text.Json;
using UmbracoAppHost.Application;

namespace UmbracoAppHost.Pages.Tests;

public sealed class PageLinkCardBlockTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_card_without_a_query_string_links_to_the_page_alone(string? query)
        => Assert.Empty(PageLinkCardBlock.Pairs(query)!);

    [Theory]
    [InlineData("action=transfer&step=1", "action=transfer|step=1")]
    [InlineData(" action = transfer & step = 1 ", "action=transfer|step=1")]
    [InlineData("step=1&action=transfer", "step=1|action=transfer")]
    [InlineData("archived", "archived=")]
    [InlineData("action=transfer&archived", "action=transfer|archived=")]
    [InlineData("filter=a=b", "filter=a=b")]
    [InlineData("id=1&id=2", "id=1|id=2")]
    public void A_query_string_is_read_as_name_and_value_pairs_in_the_order_written(string query, string expected)
        => Assert.Equal(expected, string.Join("|", PageLinkCardBlock.Pairs(query)!.Select(pair => $"{pair.Key}={pair.Value}")));

    [Theory]
    [InlineData("?action=transfer")]
    [InlineData("action=transfer#top")]
    [InlineData("=transfer")]
    [InlineData(" = transfer")]
    [InlineData("action=transfer&")]
    [InlineData("&action=transfer")]
    [InlineData("action=transfer&&step=1")]
    public void A_query_string_that_is_not_name_value_pairs_is_refused_when_the_block_is_saved(string query)
    {
        Assert.Null(PageLinkCardBlock.Pairs(query));
        Assert.Equal([PageLinkCardBlock.QueryProblem], Validate(new { values = new[] { new { alias = "query", value = query } } }));
    }

    [Fact]
    public void A_block_without_a_readable_query_string_is_saved_as_it_is()
    {
        Assert.Empty(Validate(new { }));
        Assert.Empty(Validate(new { values = "none" }));
        Assert.Empty(Validate(new { values = Array.Empty<object>() }));
        Assert.Empty(Validate(new { values = new[] { new { alias = "label", value = "?not a query" } } }));
        Assert.Empty(Validate(new { values = new[] { new { alias = "query", value = 7 } } }));
        Assert.Empty(Validate(new { values = new[] { new { alias = "query", value = "action=transfer&step=1" } } }));
    }

    private static List<string> Validate(object block)
    {
        var errors = new List<string>();
        new PageLinkCardBlock().Validate(JsonSerializer.SerializeToElement(block), errors);
        return errors;
    }
}
