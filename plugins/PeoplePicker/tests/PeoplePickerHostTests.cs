using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AurorisNet.AppBlocks.Blocks;
using AurorisNet.AppBlocks.Forms;
using HtmlAgilityPack;
using IdentityServer.Directory;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ViewComponents;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Manifest;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.PeoplePicker;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Tests;

public sealed class PeoplePickerHostTests
{
    [Fact]
    public async Task The_picker_alone_installs_its_element_and_serves_its_partial_assets_and_lookup()
    {
        var cancellation = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(PeoplePickerHostTests).Assembly,
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            VirtualPath = "/portal",
            ConfigureBuilder = builder =>
            {
                builder.Services.AddScoped<IFormResource, DirectoryForm>();
                builder.Services.AddSingleton<IPeoplePickerDirectory, ExampleDirectory>();
            },
        }, cancellation);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var libraries = services.GetServices<ThemeLibrary>().Select(library => library.Assembly)
            .Where(assembly => assembly.GetTypes().Any(type => typeof(IAppHostPlugin).IsAssignableFrom(type) && !type.IsAbstract));
        Assert.Equal([typeof(PeoplePickerPlugin).Assembly], libraries);
        Assert.Equal("50", site.App.Configuration["Directory:MaxTake"]);
        var controllers = services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items.OfType<ControllerActionDescriptor>();
        Assert.Contains(controllers, action => action.ControllerTypeInfo.AsType() == typeof(PeoplePickerController));
        Assert.DoesNotContain(controllers, action => action.ControllerTypeInfo.Assembly.GetName().Name == "DirectoryAccounts");
        var manifests = await services.GetRequiredService<IPackageManifestService>().GetAllPackageManifestsAsync();
        Assert.DoesNotContain(manifests.SelectMany(manifest => manifest.Extensions), extension =>
            JsonSerializer.SerializeToElement(extension).TryGetProperty("alias", out var alias)
            && alias.GetString()?.StartsWith("DirectoryAccounts.", StringComparison.Ordinal) == true);
        // The host assembly holds every plugin, and this site chose the picker alone.
        Assert.DoesNotContain(controllers, action => action.ControllerTypeInfo.AsType() == typeof(UmbracoAppHost.Authentication.ApplicationAccountController));
        Assert.DoesNotContain(services.GetRequiredService<IViewComponentDescriptorCollectionProvider>().ViewComponents.Items,
            component => component.TypeInfo.AsType() == typeof(UmbracoAppHost.Pages.AuthoredSignInPageViewComponent));
        var manifestIds = manifests.Select(manifest => manifest.Id ?? manifest.Name).ToArray();
        Assert.Contains("PeoplePicker", manifestIds);
        foreach (var leftOut in new[] { "AppHost.Authentication", "AppHost.Pages", "BackOfficeExperience" })
            Assert.DoesNotContain(leftOut, manifestIds);
        var picker = Assert.Single(services.GetServices<IAppBlockPlugin>().OfType<PeoplePickerBlock>());
        var types = services.GetRequiredService<IContentTypeService>();
        var element = types.Get(picker.Alias);
        Assert.NotNull(element);
        Assert.True(element.IsElement);
        Assert.Equal(Guid.Parse("44e68f89-6ea4-706e-5916-89cd86c0d32a"), element.Key);
        Assert.Equal("Umbraco.TrueFalse", element.PropertyTypes.Single(p => p.Alias == "allowAnonymous").PropertyEditorAlias);

        var formsContainer = types.Get(BlockDefinitionKeys.FormsContainerAlias)!;
        var grid = (await services.GetRequiredService<IDataTypeService>().GetAsync(formsContainer.PropertyTypes.Single(p => p.Alias == "forms").DataTypeKey))!;
        var configuration = JsonSerializer.SerializeToNode(grid.ConfigurationData)!;
        var formType = types.Get("appForm")!.Key;
        var area = configuration["blocks"]!.AsArray().Single(b => b!["contentElementTypeKey"]!.GetValue<Guid>() == formType)!
            ["areas"]!.AsArray().First()!["key"]!.GetValue<Guid>();
        var templates = services.GetRequiredService<ITemplateService>();
        const string view = "@inherits UmbracoViewPage\n@await Component.InvokeAsync(\"AppBlocks\", new { page = Model })";
        Assert.True((await templates.CreateAsync("Directory", "Directory", view, Constants.Security.SuperUserKey)).Success);
        var template = (await templates.GetAsync("Directory"))!;
        var strings = services.GetRequiredService<IShortStringHelper>();
        var pageType = new ContentType(strings, Constants.System.Root)
        {
            Alias = "directoryTest", Name = "Directory", AllowedAsRoot = true, AllowedTemplates = [template], Variations = ContentVariation.Culture,
        };
        pageType.SetDefaultTemplate(template);
        pageType.AddPropertyType(new PropertyType(strings, grid) { Alias = "content", Name = "Content" });
        Assert.True((await types.CreateAsync(pageType, Constants.Security.SuperUserKey)).Success);
        var content = services.GetRequiredService<IContentService>();
        var culture = await services.GetRequiredService<ILanguageService>().GetDefaultIsoCodeAsync();
        var blockKey = Guid.NewGuid();
#pragma warning disable CS0618
        var page = content.Create("Directory", Constants.System.Root, pageType.Alias);
        page.SetCultureName("Directory", culture);
        page.TemplateId = template.Id;
        page.SetValue("content", FormBlocks(area, blockKey, element.Key, hiddenName: true));
        Assert.True(content.Save(page).Success);
        var publication = content.Publish(page, ["*"]);
        Assert.True(publication.Success, string.Join(", ", publication.EventMessages?.GetAll().Select(message => message.Message) ?? []));
        var publicBlock = Guid.NewGuid();
        var publicPage = content.Create("Public directory", Constants.System.Root, pageType.Alias);
        publicPage.SetCultureName("Public directory", culture);
        publicPage.TemplateId = template.Id;
        publicPage.SetValue("content", FormBlocks(area, publicBlock, element.Key, false, ("allowAnonymous", "1")));
        Assert.True(content.Save(publicPage).Success);
        Assert.True(content.Publish(publicPage, ["*"]).Success);
#pragma warning restore CS0618
        await site.WaitForPublishedAsync(page.Key);
        await site.WaitForPublishedAsync(publicPage.Key);
        using var client = site.CreateClient();
        const string pageQuery = "?parent=12%2634&tab=details";
        var html = await client.GetStringAsync(site.PathBase + "/" + pageQuery, cancellation);
        var route = $"{site.PathBase}/api/people-picker/{page.Key}/{blockKey}";
        Assert.Contains("Sign in to choose an account", html);
        Assert.DoesNotContain($"data-endpoint=\"{route}", html);
        Assert.Contains("mountPeoplePicker", await client.GetStringAsync(site.PathBase + "/App_Plugins/PeoplePicker/people-picker.js", cancellation));
        using var unauthenticated = await client.GetAsync(QueryHelpers.AddQueryString(route + "?s=Example", "appPageQuery", pageQuery), cancellation);
        Assert.Equal(HttpStatusCode.Forbidden, unauthenticated.StatusCode);
        var member = site.CreateMember("staff", "staff@example.invalid", "Staff member");
        using var staff = await site.SignInMemberAsync(member);
        var signedInHtml = await staff.GetStringAsync(site.PathBase + "/" + pageQuery, cancellation);
        Assert.Contains("Search our directory", signedInHtml);
        Assert.Contains($"src=\"{site.PathBase}/App_Plugins/ApplicationBlocks/account-picker.js\"", signedInHtml);
        Assert.Contains("data-current-name", signedInHtml);
        var endpoint = PickerEndpoint(signedInHtml);
        Assert.Equal(route, endpoint.AbsolutePath);
        var query = QueryHelpers.ParseQuery(endpoint.Query);
        Assert.Equal(culture, query["appCulture"].ToString(), ignoreCase: true);
        Assert.Equal(pageQuery, query["appPageQuery"].ToString());
        using var noParent = await staff.GetAsync(route + "?s=Example", cancellation);
        Assert.Equal(HttpStatusCode.Forbidden, noParent.StatusCode);
        using var lookup = await staff.GetAsync(QueryHelpers.AddQueryString(endpoint.PathAndQuery, "s", "Example"), cancellation);
        Assert.Equal(HttpStatusCode.OK, lookup.StatusCode);
        Assert.True(lookup.Headers.CacheControl?.NoStore);
        var result = JsonNode.Parse(await lookup.Content.ReadAsStringAsync(cancellation))!;
        var found = Assert.Single(result["items"]!.AsArray())!;
        Assert.Equal("Example Person", found["displayName"]!.GetValue<string>());
        var selected = JsonNode.Parse(await staff.GetStringAsync(QueryHelpers.AddQueryString(endpoint.PathAndQuery, "sid", found["sid"]!.GetValue<string>()), cancellation))!;
        Assert.Equal(found["sid"]!.GetValue<string>(), selected["person"]!["sid"]!.GetValue<string>());
        var publicHtml = await client.GetStringAsync(site.PathBase + "/public-directory/" + pageQuery, cancellation);
        Assert.DoesNotContain("data-current-name", publicHtml);
        var publicEndpoint = PickerEndpoint(publicHtml);
        Assert.Equal($"{site.PathBase}/api/people-picker/{publicPage.Key}/{publicBlock}", publicEndpoint.AbsolutePath);
        using var publicSearch = await client.GetAsync(QueryHelpers.AddQueryString(publicEndpoint.PathAndQuery, "s", "Example"), cancellation);
        Assert.Equal(HttpStatusCode.OK, publicSearch.StatusCode);
        using var publicSelection = await client.GetAsync(QueryHelpers.AddQueryString(publicEndpoint.PathAndQuery, "sid", found["sid"]!.GetValue<string>()), cancellation);
        Assert.Equal(HttpStatusCode.OK, publicSelection.StatusCode);

        Uri PickerEndpoint(string markup)
        {
            var document = new HtmlDocument();
            document.LoadHtml(markup);
            var node = Assert.Single(document.DocumentNode.Descendants("div"), node => node.Attributes.Contains("data-app-account-picker"));
            var endpoint = node.Attributes["data-endpoint"];
            Assert.NotNull(endpoint);
            return new Uri(site.Address, WebUtility.HtmlDecode(endpoint.Value));
        }
    }

    private static string FormBlocks(Guid area, Guid picker, Guid pickerType, bool hiddenName, params (string Alias, object Value)[] access)
    {
        var form = Guid.NewGuid();
        var binding = Guid.NewGuid();
        var identity = Guid.NewGuid();
        var name = Guid.NewGuid();
        object Data(Guid key, Guid contentTypeKey, params (string Alias, object Value)[] properties) =>
            new { key, contentTypeKey, values = properties.Select(property => new { alias = property.Alias, value = property.Value }) };
        object Layout(Guid contentKey, params object[] areas) => new { contentKey, columnSpan = 12, rowSpan = 1, areas };
        object Value(string editor, object[] roots, object[] blocks, params Guid[] keys) => new
        {
            layout = new Dictionary<string, object[]> { [editor] = roots }, contentData = blocks, settingsData = Array.Empty<object>(),
            expose = keys.Select(contentKey => new { contentKey }),
        };
        var resource = Value("Umbraco.SingleBlock", [Layout(binding)],
            [Data(binding, BlockDefinitionKeys.Key("appFormInterface"), ("resource", "directory"))], binding);
        var fields = new { key = area, items = new[] { Layout(identity), Layout(name), Layout(picker) } };
        return JsonSerializer.Serialize(Value("Umbraco.BlockGrid", [Layout(form, fields)],
        [
            Data(form, BlockDefinitionKeys.Key("appForm"), ("heading", "Directory"), ("formInterface", resource)),
            Data(identity, BlockDefinitionKeys.Key("appText"), ("field", "personId"), ("label", "ID")),
            Data(name, BlockDefinitionKeys.Key("appText"), ("field", "personName"), ("label", "Name"), (AppBlockField.HiddenAlias, hiddenName ? "1" : "0")),
            Data(picker, pickerType, [("identityField", "personId"), ("nameField", "personName"),
                ("entireDomain", "1"), ("label", "Search our directory"), .. access]),
        ], form, identity, name, picker));
    }

    private sealed class DirectoryForm : IFormResource
    {
        public string Alias => "directory";
        public string ContractVersion => "1";
        public IReadOnlyList<FormField> Fields { get; } = [new("personId", "ID", "text"), new("personName", "Name", "text")];
        public Task<FormResult> InitializeAsync(FormExecutionContext context, CancellationToken ct) =>
            Task.FromResult(context.Parameters?.GetValueOrDefault("parent") == "12&34"
                ? FormResult.Ok(new FormRecord(null, null, new Dictionary<string, object?>(), new(Create: true)))
                : FormResult.Denied());
        public Task<FormResult> LoadAsync(string key, FormExecutionContext context, CancellationToken ct) => Task.FromResult(FormResult.Missing());
        public Task<FormResult> CreateAsync(JsonElement input, FormExecutionContext context, CancellationToken ct) => throw new NotSupportedException();
        public Task<FormResult> UpdateAsync(string key, JsonElement input, string? checksum, FormExecutionContext context, CancellationToken ct) => throw new NotSupportedException();
        public Task<FormResult> DeleteAsync(string key, string? checksum, FormExecutionContext context, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class ExampleDirectory : IPeoplePickerDirectory
    {
        private readonly DirectoryUser person = new()
        {
            Sid = "S-1-5-21-1-2-3-1001", Guid = Guid.NewGuid().ToString(), AccountName = "DOMAIN\\example",
            UserName = "example", DisplayName = "Example Person", Enabled = true,
        };
        public Task<IReadOnlyList<DirectoryUser>> SearchAsync(PeoplePickerSettings settings, IReadOnlyList<string> terms, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DirectoryUser>>([person]);
        public Task<DirectoryUser?> FindAsync(PeoplePickerSettings settings, string sid, CancellationToken ct) =>
            Task.FromResult(sid == person.Sid ? person : null);
    }
}
