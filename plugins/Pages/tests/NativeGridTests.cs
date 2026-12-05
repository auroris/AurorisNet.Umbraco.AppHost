using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.Serialization;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Pages.Tests;

/// <summary>A host template that renders a Block Grid with Umbraco's own helper gets Pages' grid partials.</summary>
[Collection("Pages sites")]
public sealed partial class NativeGridTests
{
    private const string CellAlias = "nativeGridTestCell";
    private const string ColumnsAlias = "nativeGridTestColumns";

    [Fact]
    public async Task Native_grid_partials_carry_their_geometry_in_data_attributes_and_link_the_stylesheet_that_reads_them()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(NativeGridTests).Assembly,
            FirstBootGroup = "Settings",
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            TestLoginRoute = false,
        }, cancellation);
        // The host's own layout and block partials, as a site with its own theme supplies them.
        var views = Path.Combine(site.Root, "Views");
        var components = Directory.CreateDirectory(Path.Combine(views, "Partials", "blockgrid", "Components")).FullName;
        await System.IO.File.WriteAllTextAsync(Path.Combine(views, "NativeGridLayout.cshtml"),
            "<!doctype html><html><head><title>Native grid</title></head><body>@RenderBody()</body></html>", cancellation);
        await System.IO.File.WriteAllTextAsync(Path.Combine(components, CellAlias + ".cshtml"),
            "@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage<Umbraco.Cms.Core.Models.Blocks.BlockGridItem>\n<p>native-grid-cell</p>", cancellation);
        await System.IO.File.WriteAllTextAsync(Path.Combine(components, ColumnsAlias + ".cshtml"),
            "@using Umbraco.Extensions\n@inherits Umbraco.Cms.Web.Common.Views.UmbracoViewPage<Umbraco.Cms.Core.Models.Blocks.BlockGridItem>\n"
            + "@await Html.GetBlockGridItemAreasHtmlAsync(Model)", cancellation);

        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var page = await InstallPageAsync(services);
        await site.WaitForPublishedAsync(page);
        using var client = site.CreateClient();
        var html = await client.GetStringAsync("/", cancellation);

        Assert.Equal(4, Regex.Matches(html, "native-grid-cell").Count);
        var grid = html[html.IndexOf("<div class=\"umb-block-grid\"", StringComparison.Ordinal)..];
        Assert.DoesNotMatch(StyleAttribute(), grid);
        Assert.Contains("<div class=\"umb-block-grid\" data-grid-columns=\"12\">", grid);
        Assert.Matches("class=\"umb-block-grid__area-container\"\\s+data-area-grid-columns=\"12\"", grid);
        // The grid inside an area is as many columns wide as the area spans.
        Assert.Matches("data-area-col-span=\"8\"\\s+data-area-row-span=\"1\"\\s+data-area-alias=\"main\"\\s+data-grid-columns=\"8\"", grid);
        Assert.Matches("data-area-col-span=\"4\"\\s+data-area-row-span=\"1\"\\s+data-area-alias=\"aside\"\\s+data-grid-columns=\"4\"", grid);
        Assert.Matches("data-col-span=\"4\"\\s+data-row-span=\"2\"", grid);

        // AppBlocks' page assets write the stylesheet into whatever layout renders the page.
        var head = html[..html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase)];
        var link = Assert.Single(Regex.Matches(head, "<link [^>]*href=\"/App_Plugins/Pages/block-grid.css\"[^>]*>"));
        Assert.Contains("rel=\"stylesheet\"", link.Value);
        using var css = await client.GetAsync("/App_Plugins/Pages/block-grid.css", cancellation);
        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        var rules = await css.Content.ReadAsStringAsync(cancellation);
        Assert.Contains(".umb-block-grid__area[data-grid-columns=\"8\"] { --umb-block-grid--grid-columns: 8; }", rules);
        Assert.Contains(".umb-block-grid__layout-item[data-row-span=\"2\"] { --umb-block-grid--item-row-span: 2; }", rules);
    }

    private static async Task<Guid> InstallPageAsync(IServiceProvider services)
    {
        var strings = services.GetRequiredService<IShortStringHelper>();
        var types = services.GetRequiredService<IContentTypeService>();
        var dataTypes = services.GetRequiredService<IDataTypeService>();
        var cell = new ContentType(strings, -1) { Alias = CellAlias, Name = "Native grid cell", IsElement = true };
        var columns = new ContentType(strings, -1) { Alias = ColumnsAlias, Name = "Native grid columns", IsElement = true };
        Assert.True((await types.CreateAsync(cell, Constants.Security.SuperUserKey)).Success);
        Assert.True((await types.CreateAsync(columns, Constants.Security.SuperUserKey)).Success);
        Guid main = Guid.NewGuid(), aside = Guid.NewGuid();
        var grid = new DataType(services.GetRequiredService<DataEditorCollection>().First(editor => editor.Alias == "Umbraco.BlockGrid"),
            services.GetRequiredService<IConfigurationEditorJsonSerializer>())
        {
            Name = "Native grid test", EditorUiAlias = "Umb.PropertyEditorUi.BlockGrid",
            ConfigurationData = new Dictionary<string, object>
            {
                ["gridColumns"] = 12,
                ["blocks"] = new object[]
                {
                    new { contentElementTypeKey = cell.Key, allowAtRoot = true, allowInAreas = true },
                    new { contentElementTypeKey = columns.Key, allowAtRoot = true, allowInAreas = false, areas = new object[]
                    {
                        new { key = main, alias = "main", columnSpan = 8 },
                        new { key = aside, alias = "aside", columnSpan = 4 },
                    } },
                },
            },
        };
        Assert.True((await dataTypes.CreateAsync(grid, Constants.Security.SuperUserKey)).Success);

        var templates = services.GetRequiredService<ITemplateService>();
        const string view = "@using Umbraco.Extensions\n@inherits UmbracoViewPage\n@{ Layout = \"~/Views/NativeGridLayout.cshtml\"; }\n"
            + "@await Html.GetBlockGridHtmlAsync(Model, \"body\")";
        Assert.True((await templates.CreateAsync("Native grid page", "NativeGridPage", view, Constants.Security.SuperUserKey)).Success);
        var template = (await templates.GetAsync("NativeGridPage"))!;
        var pageType = new ContentType(strings, Constants.System.Root)
        {
            Alias = "nativeGridTestPage", Name = "Native grid page", AllowedAsRoot = true, Variations = ContentVariation.Culture,
            AllowedTemplates = [template],
        };
        pageType.SetDefaultTemplate(template);
        pageType.AddContentType(types.Get("sitePresentation")!);
        pageType.AddPropertyType(new PropertyType(strings, grid) { Alias = "body", Name = "Body" });
        Assert.True((await types.CreateAsync(pageType, Constants.Security.SuperUserKey)).Success);

        // Columns (12) holding a cell spanning 8 of its area's 8 and a cell 4 of 8 spanning two rows,
        // then a cell spanning 4 of the aside's 4, and a cell 6 wide at the root.
        Guid columnsKey = Guid.NewGuid(), a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid(), d = Guid.NewGuid();
        JsonObject Item(Guid key, int span, int rows = 1, JsonArray? areas = null) => new()
        {
            ["contentKey"] = key, ["columnSpan"] = span, ["rowSpan"] = rows, ["areas"] = areas ?? [],
        };
        JsonObject Content(Guid key, Guid type) => new() { ["key"] = key, ["contentTypeKey"] = type, ["values"] = new JsonArray() };
        var value = new JsonObject
        {
            ["layout"] = new JsonObject { ["Umbraco.BlockGrid"] = new JsonArray(
                Item(columnsKey, 12, areas: [
                    new JsonObject { ["key"] = main, ["items"] = new JsonArray(Item(a, 8), Item(b, 4, rows: 2)) },
                    new JsonObject { ["key"] = aside, ["items"] = new JsonArray(Item(c, 4)) },
                ]),
                Item(d, 6)) },
            ["contentData"] = new JsonArray(Content(columnsKey, columns.Key), Content(a, cell.Key), Content(b, cell.Key),
                Content(c, cell.Key), Content(d, cell.Key)),
            ["settingsData"] = new JsonArray(),
            ["expose"] = new JsonArray(new[] { columnsKey, a, b, c, d }
                .Select(key => (JsonNode)new JsonObject { ["contentKey"] = key, ["culture"] = null, ["segment"] = null }).ToArray()),
        }.ToJsonString();

        var contents = services.GetRequiredService<IContentService>();
#pragma warning disable CS0618
        var page = contents.Create("Native grid", Constants.System.Root, pageType.Alias);
        page.TemplateId = template.Id;
        page.SetCultureName("Native grid", "en");
        page.SetValue("body", value);
        Assert.True(contents.Save(page).Success);
        Assert.True(contents.Publish(page, ["en"]).Success);
#pragma warning restore CS0618
        return page.Key;
    }

    [GeneratedRegex(@"\sstyle\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttribute();
}
