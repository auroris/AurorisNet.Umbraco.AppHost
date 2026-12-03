using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Pages.Tests;

[Collection("Pages sites")]
public sealed class StandaloneGridTests
{
    [Fact]
    public async Task A_Pages_only_site_has_no_grid_entries_for_missing_element_types()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(StandaloneGridTests).Assembly,
            FirstBootGroup = "Settings",
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            TestLoginRoute = false,
        }, TestContext.Current.CancellationToken);
        using var scope = site.CreateScope();
        var types = scope.ServiceProvider.GetRequiredService<IContentTypeService>();
        var dataTypes = scope.ServiceProvider.GetRequiredService<IDataTypeService>();
        Assert.Null(types.Get("appReport"));
        foreach (var name in new[] { "Website: Page blocks", "Application: Application blocks" })
        {
            var grid = await dataTypes.GetAsync(name);
            Assert.NotNull(grid);
            var blocks = JsonSerializer.SerializeToElement(grid.ConfigurationData).GetProperty("blocks").EnumerateArray().ToArray();
            Assert.NotEmpty(blocks);
            foreach (var block in blocks)
            {
                var key = block.GetProperty("contentElementTypeKey").GetGuid();
                Assert.True(types.Get(key)?.IsElement, $"{name} allows a missing element {key}.");
            }
        }
    }
}
