using System.Net.Http.Json;
using System.Text.Json;
using IdentityServer.Sso;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Umbraco.Cms.Core.Manifest;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost;

#if WITHOUT_PAGES_AND_REPORTS
[assembly: Umbraco.Cms.Core.Composing.DisableComposer(typeof(UmbracoAppHost.Pages.PagesPlugin))]
[assembly: Umbraco.Cms.Core.Composing.DisableComposer(typeof(UmbracoAppHost.Reports.ReportsPlugin))]
#endif
#if WITHOUT_SELECTED_PLUGINS
[assembly: Umbraco.Cms.Core.Composing.DisableComposer(typeof(UmbracoAppHost.WebsiteTheme.WebsiteThemePlugin))]
[assembly: Umbraco.Cms.Core.Composing.DisableComposer(typeof(UmbracoAppHost.PeoplePicker.PeoplePickerPlugin))]
#endif
#if WITHOUT_SELECTED_PLUGINS || WITHOUT_PREVIEW_PLUGIN
[assembly: Umbraco.Cms.Core.Composing.DisableComposer(typeof(UmbracoAppHost.Authentication.AuthenticationPlugin))]
#endif
#if WITHOUT_PREVIEW_PLUGIN
[assembly: Umbraco.Cms.Core.Composing.DisableComposer(typeof(UmbracoAppHost.BlockPreviews.BlockPreviewsPlugin))]
#endif

var builder = WebApplication.CreateBuilder(args);
#if WITHOUT_PREVIEW_PLUGIN
// Keep an old installation's setting to exercise composer selection on an upgraded host.
builder.Configuration["BlockPreview:BlockGrid:Enabled"] = "true";
#endif
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Configuration["InstanceRoot"] = Path.Combine(builder.Environment.ContentRootPath, "instance");
// Keep Umbraco's background jobs from writing to SQLite while the checks below do.
builder.Configuration["Umbraco:CMS:DistributedJobs:Delay"] = "01:00:00";
builder.Configuration["Umbraco:CMS:Global:DatabaseServerMessenger:TimeBetweenSyncOperations"] = "01:00:00";
builder.Configuration["Umbraco:CMS:Global:DatabaseServerRegistrar:WaitTimeBetweenCalls"] = "01:00:00";
builder.AddUmbracoAppHost();

await using var app = builder.Build();
await app.UseUmbracoAppHostAsync();
await app.StartAsync();
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    var runtime = app.Services.GetRequiredService<IRuntimeState>();
    var routing = app.Services.GetRequiredService<IContentRoutingReadiness>();
    while (runtime.Level != RuntimeLevel.BootFailed && (runtime.Level != RuntimeLevel.Run || !routing.IsReady))
        await Task.Delay(100, timeout.Token);
    if (runtime.Level != RuntimeLevel.Run)
        throw new InvalidOperationException($"Umbraco finished startup at {runtime.Level}.", runtime.BootFailedException);

    using var scope = app.Services.CreateScope();
    var types = scope.ServiceProvider.GetRequiredService<IContentTypeService>();
    var actions = scope.ServiceProvider.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items;
    var manifests = await scope.ServiceProvider.GetRequiredService<IPackageManifestService>().GetAllPackageManifestsAsync();
    var controllers = actions.OfType<ControllerActionDescriptor>().Select(action => action.ControllerTypeInfo.AsType()).ToHashSet();
    var directory = typeof(DirectoryAccounts.DirectoryAccountsController);
    var hasDirectoryActions = controllers.Contains(directory);
    var hasDirectoryManifest = manifests.SelectMany(manifest => manifest.Extensions).Any(extension =>
        JsonSerializer.SerializeToElement(extension).TryGetProperty("alias", out var alias)
        && alias.GetString() == "DirectoryAccounts.CollectionAction.User");
    var hasDirectoryService = scope.ServiceProvider.GetService<DirectoryAccounts.DirectoryAccountService>() is not null;
    var hasBreakGlass = scope.ServiceProvider.GetService<BreakGlass.ConfiguredAdminPassword>() is not null;
#if WITHOUT_SELECTED_PLUGINS || WITHOUT_PREVIEW_PLUGIN
    if (hasDirectoryActions || hasDirectoryManifest || hasDirectoryService || hasBreakGlass)
        throw new InvalidOperationException("Disabled Authentication still contributes Directory Accounts or BreakGlass.");
#else
    if (!hasDirectoryActions || !hasDirectoryManifest || !hasDirectoryService || !hasBreakGlass)
        throw new InvalidOperationException("Authentication is missing Directory Accounts or BreakGlass.");
#endif
#if WITHOUT_PAGES_AND_REPORTS
    if (types.Get("webPage") is not null || types.Get("reportPage") is not null || types.Get("appReport") is not null
        || scope.ServiceProvider.GetService<UmbracoAppHost.Reports.ReportAccessPolicy>() is not null
        || scope.ServiceProvider.GetService<AurorisNet.AppBlocks.InteractiveReports.DataSources.PublishedReportCatalog>() is not null
        || controllers.Any(type => type.Assembly == typeof(AurorisNet.AppBlocks.InteractiveReportsComposer).Assembly)
        || manifests.Any(manifest => manifest.Id is "BackOfficeExperience" or "AppBlocks.InteractiveReports" or "AppHost.Pages"))
        throw new InvalidOperationException("Disabled Pages or Reports still contributes schema, services, controllers or manifests.");
    if (types.Get("appForm") is null) throw new InvalidOperationException("Missing the enabled AppBlocks forms.");
#else
    _ = scope.ServiceProvider.GetRequiredService<UmbracoAppHost.Reports.ReportAccessPolicy>();
    var webPage = types.Get("webPage") ?? throw new InvalidOperationException("Missing webPage.");
    var signInAllowed = webPage.AllowedTemplates!.Any(template => template.Alias == "SiteSignIn");
    var identityLink = scope.ServiceProvider.GetService<IMemberBackOfficeLink>();
#if !WITHOUT_PREVIEW_PLUGIN
    var previewStyles = scope.ServiceProvider
        .GetRequiredService<Microsoft.Extensions.Options.IOptions<Umbraco.Community.BlockPreview.BlockPreviewOptions>>()
        .Value.BlockGrid.Stylesheets;
    if (!previewStyles.Contains("/dist/css/app.css"))
        throw new InvalidOperationException("Block previews are missing the enabled application theme's stylesheet.");
#if WITHOUT_SELECTED_PLUGINS
    if (previewStyles.Contains("/dist/css/site.css"))
        throw new InvalidOperationException("Disabled WebsiteTheme still contributes its preview stylesheet.");
#else
    if (!previewStyles.Contains("/dist/css/site.css"))
        throw new InvalidOperationException("Block previews are missing the enabled website theme's stylesheet.");
#endif
#endif
#if WITHOUT_SELECTED_PLUGINS || WITHOUT_PREVIEW_PLUGIN
    if (signInAllowed || identityLink is not null) throw new InvalidOperationException("Disabled Authentication still contributes page or identity registrations.");
#else
    if (!signInAllowed || identityLink is null) throw new InvalidOperationException("Authentication's page or identity registration is missing.");
#endif
    // Umbraco stores the ordered children with consecutive sort positions after uSync imports them.
    var pageChildren = webPage.AllowedContentTypes!.OrderBy(child => child.SortOrder).Select(child => child.Alias);
    if (!pageChildren.SequenceEqual(["appHostWebsite", "webPage", "reportPage", "paperReport"]))
        throw new InvalidOperationException($"Unexpected children of Web Page: {string.Join(", ", pageChildren)}.");
    foreach (var alias in new[] { "appForm", "appReport", "paperReport", "webPage" })
        if (types.Get(alias) is null) throw new InvalidOperationException($"Missing installed content type {alias}.");

    var pickerAction = controllers.Contains(typeof(UmbracoAppHost.PeoplePicker.PeoplePickerController));
    var hasSsoActions = controllers.Contains(typeof(MemberLoginController));
    var hasSsoCatalog = scope.ServiceProvider.GetService<SsoProviderCatalog>() is not null;
#if WITHOUT_SELECTED_PLUGINS
    if (hasSsoActions || hasSsoCatalog)
        throw new InvalidOperationException("Disabling Authentication left its SSO actions or services active.");
#else
    if (!hasSsoActions || !hasSsoCatalog)
        throw new InvalidOperationException("Registering SSO through Authentication or the host must retain its actions and services.");
#endif
    var hasPreviewActions = controllers.Contains(typeof(Umbraco.Community.BlockPreview.Controllers.BlockPreviewApiController));
    var hasPreviewEntry = manifests.SelectMany(manifest => manifest.Extensions).Any(extension =>
        JsonSerializer.SerializeToElement(extension).TryGetProperty("alias", out var alias)
        && alias.GetString() == "Umbraco.Community.BlockPreview.EntryPoint");
#if WITHOUT_PREVIEW_PLUGIN
    if (hasPreviewActions || hasPreviewEntry)
        throw new InvalidOperationException("Disabling BlockPreviews left its native controller or backoffice entry point active.");
#else
    if (!hasPreviewActions || !hasPreviewEntry)
        throw new InvalidOperationException("BlockPreviews is missing its native controller or backoffice entry point.");
#endif
    if (!manifests.Any(manifest => manifest.Id == "AppHost.Pages"))
        throw new InvalidOperationException("Pages did not register its child-links preview.");
    var hasSignInPreview = manifests.Any(manifest => manifest.Id == "AppHost.Authentication");
#if WITHOUT_SELECTED_PLUGINS || WITHOUT_PREVIEW_PLUGIN
    if (hasSignInPreview) throw new InvalidOperationException("Disabled Authentication still contributes its sign-in preview.");
#else
    if (!hasSignInPreview) throw new InvalidOperationException("Authentication did not register its sign-in preview.");
#endif
    var pickerManifest = manifests.Any(manifest => manifest.Extensions.Any(extension =>
        JsonSerializer.SerializeToElement(extension).TryGetProperty("alias", out var alias) && alias.GetString() == "AppHost.PeoplePicker.Preview"));
#if WITHOUT_SELECTED_PLUGINS
    if (pickerAction || pickerManifest)
        throw new InvalidOperationException($"Disabled PeoplePicker remains discoverable (controller={pickerAction}, manifest={pickerManifest}).");
#else
    if (!pickerAction || !pickerManifest)
        throw new InvalidOperationException($"Enabled PeoplePicker missing (controller={pickerAction}, manifest={pickerManifest}).");
#endif
    var websiteGrid = await scope.ServiceProvider.GetRequiredService<IDataTypeService>()
        .GetAsync(Guid.Parse("4e58ea14-d11c-9f3c-424c-0791b0935703")) ?? throw new InvalidOperationException("Missing Website grid.");
    var pickerKey = Guid.Parse("44e68f89-6ea4-706e-5916-89cd86c0d32a");
    var allowsPicker = JsonSerializer.SerializeToElement(websiteGrid.ConfigurationData).GetProperty("blocks")
        .EnumerateArray().Any(block => block.GetProperty("contentElementTypeKey").GetGuid() == pickerKey);
#if WITHOUT_SELECTED_PLUGINS
    if (allowsPicker || types.Get("appPeoplePicker") is not null) throw new InvalidOperationException("Disabled PeoplePicker contributed a block or grid allowance.");
#else
    if (!allowsPicker || types.Get("appPeoplePicker")?.Key != pickerKey) throw new InvalidOperationException("Enabled PeoplePicker must supply its block and grid allowance.");
#endif
    var dictionary = scope.ServiceProvider.GetRequiredService<IDictionaryItemService>();
    var websiteItem = await dictionary.GetAsync("datemodified");
#if WITHOUT_SELECTED_PLUGINS
    if (websiteItem is not null) throw new InvalidOperationException("Disabled WebsiteTheme leaked its dictionary through the physical host export.");
#else
    if (websiteItem is null) throw new InvalidOperationException("The WebsiteTheme foundation export was not installed.");
#endif

    var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    using var client = new HttpClient { BaseAddress = new Uri(address) };
    var backoffice = await client.GetStringAsync("/umbraco/", timeout.Token);
    if (!backoffice.Contains("importmap", StringComparison.Ordinal)) throw new InvalidOperationException("Missing backoffice import map.");
#if WITHOUT_SELECTED_PLUGINS
    var siteType = types.Get("appHostWebsite")!;
    if (siteType.DefaultTemplate?.Alias != "WebsiteHome")
        throw new InvalidOperationException("A new Web Site must be created with the Pages default template.");
    var culture = await scope.ServiceProvider.GetRequiredService<ILanguageService>().GetDefaultIsoCodeAsync();
    const string siteName = "Application only site";
    var draft = await scope.ServiceProvider.GetRequiredService<IContentEditingService>().CreateAsync(new()
    {
        ContentTypeKey = siteType.Key, TemplateKey = siteType.DefaultTemplate.Key, Properties = [],
        Variants = [new() { Name = siteName, Culture = culture }],
    }, Constants.Security.SuperUserKey);
    if (!draft.Success) throw new InvalidOperationException($"Create Web Site failed: {draft.Status}.");
    var rootKey = draft.Result.Content.Key;
    var publication = await scope.ServiceProvider.GetRequiredService<IContentPublishingService>()
        .PublishAsync(rootKey, [new() { Culture = culture }], Constants.Security.SuperUserKey);
    if (!publication.Success) throw new InvalidOperationException($"Publish Web Site failed: {publication.Status}.");
    const string hostname = "application-only.example.test";
    var domains = await scope.ServiceProvider.GetRequiredService<IDomainService>().UpdateDomainsAsync(rootKey, new()
    {
        DefaultIsoCode = culture, Domains = [new() { DomainName = hostname, IsoCode = culture }],
    });
    if (!domains.Success) throw new InvalidOperationException($"Assign Web Site domain failed: {domains.Status}.");
    using var home = new HttpRequestMessage(HttpMethod.Get, "/");
    home.Headers.Host = hostname;
    using var response = await client.SendAsync(home, timeout.Token);
    response.EnsureSuccessStatusCode();
    var homeHtml = await response.Content.ReadAsStringAsync(timeout.Token);
    if (!homeHtml.Contains("""class="app-page-title">""" + siteName + "</h1>"))
        throw new InvalidOperationException("The Pages default template did not render the new site's ApplicationTheme layout.");
#endif
    foreach (var plugin in new[] { "ApplicationBlocks", "AppBlocks.InteractiveReports", "AppBlocks.Documents" })
    {
        var manifest = await client.GetFromJsonAsync<JsonElement>($"/App_Plugins/{plugin}/umbraco-package.json", timeout.Token);
        if (manifest.GetProperty("extensions").GetArrayLength() == 0) throw new InvalidOperationException($"Empty {plugin} manifest.");
    }
#endif
    Console.WriteLine("Verified the installed AppHost plugin selection.");
}
finally
{
    await app.StopAsync();
}

#if WITHOUT_PREVIEW_PLUGIN
// This host uses the SSO package independently of AppHost Authentication.
public sealed class SiteSsoComposer : Umbraco.Cms.Core.Composing.IComposer
{
    public void Compose(Umbraco.Cms.Core.DependencyInjection.IUmbracoBuilder builder) => builder.AddSingleSignOn();
}
#endif
