namespace UmbracoAppHost.Tests;

public sealed class GridStylesheetTests
{
    /// <summary>
    /// Pages lays the published grid out and BlockPreviews the editor's preview of it, each from its own copy of one
    /// stylesheet, so a change made to one copy alone would show editors a layout the page does not have.
    /// </summary>
    [Fact]
    public void Pages_and_BlockPreviews_ship_the_same_grid_stylesheet()
    {
        var repository = Path.GetFullPath(Path.Combine(TestSite.FindProjectFolder(typeof(Program).Assembly)!, "..", ".."));
        var pages = File.ReadAllText(Path.Combine(repository, "plugins", "Pages", "src", "wwwroot", "App_Plugins", "Pages", "block-grid.css"));
        var previews = File.ReadAllText(Path.Combine(repository, "plugins", "BlockPreviews", "src", "wwwroot", "App_Plugins", "BlockPreviews.Host", "block-grid.css"));
        Assert.Contains("--umb-block-grid--grid-columns", pages);
        Assert.Equal(pages, previews);
    }
}
