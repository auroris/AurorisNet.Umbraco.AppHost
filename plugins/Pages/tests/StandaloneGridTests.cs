using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Manifest;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Authentication;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.PeoplePicker;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Pages.Tests;

[Collection("Pages sites")]
public sealed class StandaloneGridTests
{
    [Fact]
    public async Task A_Pages_only_site_has_no_grid_entry_route_or_manifest_of_a_plugin_it_left_out()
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

        // Every plugin is compiled into the one host assembly and ships its backoffice manifest beside it, so a site
        // that leaves a plugin out depends on the host to take that plugin's routes and manifest away again.
        var services = scope.ServiceProvider;
        var controllers = services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>().Select(action => action.ControllerTypeInfo.AsType()).Distinct().ToArray();
        Assert.DoesNotContain(typeof(ApplicationAccountController), controllers);
        Assert.DoesNotContain(typeof(PeoplePickerController), controllers);
        // The host's own controller is no plugin's, and stays.
        Assert.Contains(typeof(AppHostStatusController), controllers);
        var components = services.GetRequiredService<IViewComponentDescriptorCollectionProvider>().ViewComponents.Items
            .Select(component => component.TypeInfo.AsType()).ToArray();
        Assert.Contains(typeof(AuthoredSignInPageViewComponent), components);

        var manifests = (await services.GetRequiredService<IPackageManifestService>().GetAllPackageManifestsAsync())
            .Select(manifest => manifest.Id ?? manifest.Name).ToArray();
        Assert.Contains("AppHost.Pages", manifests);
        Assert.Contains("UmbracoAppHost.SiteStatus", manifests);
        foreach (var leftOut in new[] { "AppHost.Authentication", "PeoplePicker", "BackOfficeExperience" })
            Assert.DoesNotContain(leftOut, manifests);
    }
}
