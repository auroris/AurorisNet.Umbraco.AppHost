using System.Xml.Linq;
using AurorisNet.AppBlocks;
using AurorisNet.AppBlocks.Documents;
using AurorisNet.AppBlocks.InteractiveReports;
using AurorisNet.AppBlocks.Setup;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Services;
using uSync.BackOffice;
using uSync.BackOffice.Models;
using uSync.BackOffice.Services;
using uSync.BackOffice.SyncHandlers.Models;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Tests;

/// <summary>Installing AppBlocks' definitions against a real uSync import, on first boot and afterwards.</summary>
[Collection("Umbraco hosts")]
public sealed class DefinitionInstallTests
{
    private static readonly Guid OrdersInteractive = Guid.Parse("dfa6b0e6-ff22-1969-c26c-6526f38715bb");
    private static readonly Guid ApplicationGrid = Guid.Parse("97b36051-4abe-e750-6667-9cb7ee6a9a99");

    private static IEnumerable<XElement> SchemaDefinitions(string kind) =>
        new[] { typeof(AppBlocksExtensions).Assembly, typeof(AurorisNet.AppBlocks.BasicDataTypeComponents.BasicDataTypeComponentsExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.ConditionsDataTypeComponents.ConditionsDataTypeComponentsExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.ContentFormComponents.ContentFormComponentsExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.LayoutFormComponents.LayoutFormComponentsExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.BasicFormComponents.BasicFormComponentsExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.BasicListFormComponents.BasicListFormComponentsExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.Tabular.TabularExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.GroupPickerDataTypeComponent.GroupPickerDataTypeComponentComposer).Assembly, typeof(InteractiveReportsExtensions).Assembly,
            typeof(AurorisNet.AppBlocks.InteractiveReportsFormComponent.InteractiveReportsFormComponentComposer).Assembly, typeof(AppBlocksDocumentsExtensions).Assembly,
            typeof(UmbracoAppHost.PeoplePicker.PeoplePickerBlock).Assembly, typeof(UmbracoAppHost.Authentication.SiteVisitor).Assembly, typeof(UmbracoAppHost.Website.SiteMenu).Assembly }
            .SelectMany(assembly => new HostPackageDefinitions(assembly).Definitions(kind));

    /// <summary>Looks at the site when uSync reaches the first item it imports.</summary>
    private sealed class ImportProbe(IContentTypeService contentTypes, IDataTypeService dataTypes, ProbeResult result) : INotificationAsyncHandler<uSyncImportingItemNotification>
    {
        public async Task HandleAsync(uSyncImportingItemNotification notification, CancellationToken cancellationToken)
        {
            if (result.Seen) return;
            result.Seen = true;
            foreach (var definition in SchemaDefinitions("ContentTypes"))
                if (contentTypes.Get(PackageDefinitions.Key(definition)) is null) result.Missing.Add(PackageDefinitions.Alias(definition));
            foreach (var definition in SchemaDefinitions("DataTypes"))
                if (await dataTypes.GetAsync(PackageDefinitions.Key(definition)) is null) result.Missing.Add(PackageDefinitions.Alias(definition));
        }
    }

    private sealed class ProbeResult
    {
        public bool Seen { get; set; }
        public List<string> Missing { get; } = [];
    }

    [Theory]
    [InlineData("All")]
    [InlineData("Settings")]
    [OwnInstall]
    public async Task A_first_boot_installs_the_schemas_before_it_imports_anything(string group)
    {
        var probe = new ProbeResult();
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            FirstBootGroup = group,
            UseInstallSnapshot = false,
            ConfigureBuilder = builder =>
            {
                builder.Services.AddSingleton(probe);
                builder.Services.AddTransient<INotificationAsyncHandler<uSyncImportingItemNotification>, ImportProbe>();
            },
        }, TestContext.Current.CancellationToken);

        Assert.True(probe.Seen, "uSync's first boot did not import anything.");
        Assert.Empty(probe.Missing);

        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var keyValues = services.GetRequiredService<IKeyValueService>();
        Assert.Null(keyValues.GetValue("AppBlocks:ContentSteps:AppBlocks"));
        Assert.Null(keyValues.GetValue("AppBlocks:ContentSteps:UmbracoAppHost"));
        var types = services.GetRequiredService<IContentTypeService>();
        foreach (var definition in SchemaDefinitions("ContentTypes"))
        {
            var type = types.Get(PackageDefinitions.Key(definition));
            Assert.NotNull(type);
            var missing = definition.Element("GenericProperties")!.Elements("GenericProperty").Select(p => p.Element("Alias")!.Value)
                .Where(alias => !type.PropertyTypeExists(alias)).ToArray();
            Assert.True(missing.Length == 0, $"{type.Alias} lost {string.Join(", ", missing)}.");
        }
        // What the host keeps in the export is what was imported over the schema's.
        var grid = await services.GetRequiredService<IDataTypeService>().GetAsync(ApplicationGrid);
        Assert.Equal("Application: Application blocks", grid!.Name);
        Assert.Equal("TabularPaperReport", types.Get("paperReport")!.DefaultTemplate?.Alias);
        Assert.Equal(new[] { "sqlDataSource", "reportDefinition", "listOfValues", "apiEndpoint" }, types.Get("dataSources")!.AllowedContentTypes!.OrderBy(child => child.SortOrder).Select(child => child.Alias));

        foreach (var alias in new[] { "application", "appPage", "appBlockPage" }) Assert.Null(types.Get(alias));
        foreach (var alias in new[] { "appHostWebsite", "webPage" })
        {
            var pageType = types.Get(alias)!;
            Assert.Empty(pageType.PropertyTypes);
            Assert.True(pageType.PropertyTypeExists("title"));
            Assert.True(pageType.PropertyTypeExists("applicationBlocks"));
        }
        foreach (var alias in new[] { "webPageContent", "webPageSidebar", "pageNavigation", "sitePresentation", "webPageCode", "navigationMenu" })
        {
            var composition = types.Get(alias)!;
            Assert.NotEmpty(composition.PropertyGroups);
            Assert.All(composition.PropertyGroups, tab => Assert.Equal("Tab", tab.Type.ToString()));
        }

        var contents = services.GetRequiredService<IContentService>();
        if (group == "Settings")
        {
            Assert.Null(contents.GetById(OrdersInteractive));
            return;
        }
        await site.WaitForPublishedAsync(OrdersInteractive, TimeSpan.FromMinutes(2));
        Assert.Contains("\"paperReport\"", contents.GetById(OrdersInteractive)!.GetValue<string>("applicationBlocks", "en"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [OwnInstall]
    public async Task Page_and_report_text_properties_install_with_reduced_native_defaults(bool publishMemberModels)
    {
        var options = new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            UseInstallSnapshot = false,
            Settings =
            {
                ["Umbraco:CMS:InstallDefaultData:DataTypes:InstallData"] = "None",
                ["Umbraco:CMS:InstallDefaultData:MediaTypes:InstallData"] = "None",
                ["Umbraco:CMS:InstallDefaultData:MemberTypes:InstallData"] = "None",
            },
        };
        if (publishMemberModels)
        {
            const string section = "Umbraco:CMS:InstallDefaultData:DataTypes";
            options.Settings[section + ":InstallData"] = "Values";
            options.Settings[section + ":Values:0"] = Constants.DataTypes.Guids.TextstringGuid.ToString();
            options.Settings[section + ":Values:1"] = Constants.DataTypes.Guids.CheckboxGuid.ToString();
            options.Settings[section + ":Values:2"] = Constants.DataTypes.Guids.LabelDateTimeGuid.ToString();
        }
        await using var site = await TestSite.StartAsync(options, TestContext.Current.CancellationToken);
        using var scope = site.CreateScope();
        var dataTypes = scope.ServiceProvider.GetRequiredService<IDataTypeService>();
        var contentTypes = scope.ServiceProvider.GetRequiredService<IContentTypeService>();
        var pages = (await dataTypes.GetAsync(Guid.Parse("f10a6149-4e8d-47f0-a5fb-9cc5d4875701")))!;
        var reports = (await dataTypes.GetAsync(Guid.Parse("d2730911-9fbd-403d-aed6-d321593bad46")))!;
        if (publishMemberModels)
        {
            var member = await scope.ServiceProvider.GetRequiredService<IMemberTypeService>()
                .GetAsync(Guid.Parse("d59be02f-1df9-4228-aa1e-01917d806cda"));
            var published = scope.ServiceProvider.GetRequiredService<IPublishedContentTypeFactory>().CreateContentType(member!);
            Assert.NotNull(published.GetPropertyType("Username"));
        }
        else Assert.Null(await dataTypes.GetAsync(Constants.DataTypes.Guids.TextstringGuid));
        Assert.NotEqual(pages.ParentId, reports.ParentId);
        Assert.Equal("Umbraco.TextBox", pages.EditorAlias);
        Assert.Equal(pages.EditorAlias, reports.EditorAlias);
        foreach (var (type, property) in new[] { ("pageNavigation", "group"), ("pageNavigation", "link"), ("sitePresentation", "siteTitle"), ("webPageContent", "title") })
            Assert.Equal(pages.Id, contentTypes.Get(type)!.PropertyTypes.Single(p => p.Alias == property).DataTypeId);
        Assert.Equal(reports.Id, contentTypes.Get("reportPage")!.PropertyTypes.Single(p => p.Alias == "reportName").DataTypeId);
    }

    /// <summary>An invalid package schema stops the host before uSync can import content.</summary>
    [Fact]
    [OwnInstall]
    public async Task A_failed_installation_stops_the_first_boot_import()
    {
        var probe = new ProbeResult();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var site = await TestSite.StartAsync(new TestSiteOptions
            {
                Application = typeof(Program).Assembly,
                UseInstallSnapshot = false,
                ConfigureBuilder = builder =>
                {
                    builder.Services.AddSingleton(probe);
                    builder.Services.AddTransient<INotificationAsyncHandler<uSyncImportingItemNotification>, ImportProbe>();
                    // This assembly embeds no schema, so configuring its block previews fails before boot.
                    builder.Services.AddSingleton<PackageDefinitions>(new HostPackageDefinitions(typeof(DefinitionInstallTests).Assembly));
                },
            }, TestContext.Current.CancellationToken);
        });
        Assert.Contains("embedded file manifest", exception.Message);
        Assert.Contains(typeof(DefinitionInstallTests).Assembly.GetName().Name!, exception.Message);
        Assert.False(probe.Seen, "The first boot imported although the definitions failed to install.");
    }

    /// <summary>
    /// The import a person starts from the backoffice, over a working folder that still holds an older copy of AppBlocks'
    /// definitions: they stay as AppBlocks installed them, and the rest of the folder imports as usual.
    /// </summary>
    [Fact]
    public async Task An_import_cannot_put_a_stale_copy_of_an_AppBlocks_definition_back()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly }, TestContext.Current.CancellationToken);
        await site.WaitForPublishedAsync(OrdersInteractive, TimeSpan.FromMinutes(2));

        // The report block as the old export had it: no paper report, and a differently named heading.
        var stale = SchemaDefinitions("ContentTypes").Single(definition => PackageDefinitions.Alias(definition) == "appReport");
        stale.Name = "ContentType";
        stale.SetAttributeValue("Key", stale.Element("Info")!.Element("Key")!.Value);
        stale.SetAttributeValue("Alias", "appReport");
        stale.Element("Info")!.Element("Name")!.Value = "Stale report block";
        stale.Element("GenericProperties")!.Elements("GenericProperty").Single(p => p.Element("Alias")!.Value == "paperReport").Remove();
        var folder = Path.Combine(site.USyncFolder, "ContentTypes");
        Directory.CreateDirectory(folder);
        stale.Save(Path.Combine(folder, "appreport.config"));
        // A file the site added imports as it always did.
        var kept = XElement.Load(Path.Combine(AppContext.BaseDirectory, "uSync", "ContentTypes", "navigationmenu.config"));
        var name = "Site renamed menu";
        kept.Element("Info")!.Element("Name")!.Value = name;
        kept.Save(Path.Combine(folder, "navigationmenu.config"));

        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        // As the backoffice's Import button does it: the start of the process, then each handler in turn.
        var service = services.GetRequiredService<ISyncActionService>();
        await service.StartProcessAsync(new SyncStartActionRequest { HandlerAction = HandlerActions.Import });
        var actions = new List<uSyncAction>();
        foreach (var handler in service.GetActionHandlers(HandlerActions.Import, new uSyncOptions { Group = "Settings" }))
            actions.AddRange((await service.ImportHandlerAsync(new SyncActionOptions { Handler = handler.Alias, Force = true, Group = "Settings", Folders = [site.USyncFolder] }, null)).Actions);

        var cancelled = Assert.Single(actions, action => action.FileName?.EndsWith("appreport.config", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains("AppBlocks installs this definition", cancelled.Message);
        var types = services.GetRequiredService<IContentTypeService>();
        var report = types.Get("appReport")!;
        Assert.Equal("Interactive Report", report.Name);
        Assert.Contains(report.PropertyTypes, p => p.Alias == "paperReport");
        Assert.Equal(name, types.Get("navigationMenu")!.Name);
    }
}
