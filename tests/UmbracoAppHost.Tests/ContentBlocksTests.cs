using System.Text.Json.Nodes;
using System.Xml.Linq;
using AurorisNet.AppBlocks.Blocks;

namespace UmbracoAppHost.Tests;

/// <summary>
/// The content blocks in the host's saved export: its grid data type, which unlike the AppBlocks package's offers raw
/// HTML, CSS and JavaScript, and the demo page <see cref="ContentBlocksHttpTests"/> renders. AppBlocks tests the blocks themselves.
/// </summary>
public sealed class ContentBlocksTests
{
    [Fact]
    public void The_grid_offers_content_blocks_at_the_root_and_in_areas_and_groups_form_fields_separately()
    {
        var config = JsonNode.Parse(XElement.Load(Path.Combine(AppContext.BaseDirectory, "uSync", "DataTypes", "ApplicationApplicationBlocks.config"))
            .Element("Config")!.Value)!;
        var blocks = config["blocks"]!.AsArray().Select(b => b!).ToArray();
        JsonNode Block(string alias) => blocks.Single(b => b["contentElementTypeKey"]!.GetValue<string>() == BlockDefinitionKeys.Key(alias).ToString());
        var content = ApplicationStarter.Key("blockgroup:Content").ToString();
        foreach (var alias in BlockDefinitionKeys.ContentAliases)
        {
            var block = Block(alias);
            Assert.Equal(content, block["groupKey"]!.GetValue<string>());
            Assert.True(block["allowAtRoot"]!.GetValue<bool>()); // At the page level too, since 2026-10-30.
            Assert.True(block["allowInAreas"]!.GetValue<bool>());
            Assert.Empty(block["areas"]!.AsArray());
        }
        var fields = config["blockGroups"]!.AsArray().Single(group => (string?)group!["name"] == "Form fields")!["key"]!.GetValue<string>();
        foreach (var alias in BlockDefinitionKeys.FieldAliases)
            Assert.Equal(fields, Block(alias)["groupKey"]!.GetValue<string>());
    }

    /// <summary>The Content blocks page of the saved export, which shows every new block and field property.</summary>
    internal static string DemoContent() => XElement.Load(Path.Combine(ApplicationStarter.SampleExport, "Content", "content-blocks.config"))
        .Element("Properties")!.Element(ApplicationStarter.BlockPropertyAlias)!.Element("Value")!.Value;
}
