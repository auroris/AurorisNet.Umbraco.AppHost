using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using AurorisNet.AppBlocks;
using AurorisNet.AppBlocks.Documents;
using AurorisNet.AppBlocks.InteractiveReports;
using AurorisNet.AppBlocks.Setup;
using Microsoft.Extensions.Logging.Abstractions;
using UmbracoAppHost.Authentication;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Pages;
using UmbracoAppHost.Reports;

namespace UmbracoAppHost.Reinstall.Tests;

public sealed class FoundationFingerprintTests
{
    [Fact]
    public void The_reference_release_has_the_full_set_of_owned_items_and_historical_keys()
    {
        var foundation = ReferenceFoundation.Assemblies;
        var app = typeof(Program).Assembly;
        var root = TestSite.FindProjectFolder(app)!;
        var schemas = foundation.Where(a => ReinstallFiles.HasEmbeddedDirectory(a, "Schema"))
            .Concat([typeof(AppBlocksExtensions).Assembly, typeof(AppBlocksDocumentsExtensions).Assembly,
                typeof(InteractiveReportsExtensions).Assembly,
                typeof(AurorisNet.AppBlocks.InteractiveReportsFormComponent.InteractiveReportsFormComponentComposer).Assembly])
            // The other AppBlocks components the reference site composes. Each ships its own definitions.
            .Concat(new[] { "ScheduleFormComponent", "PeoplePickerFormComponent", "AntiSpamFormComponent", "AttachmentsFormComponent",
                "BasicDataTypeComponents", "ConditionsDataTypeComponents", "ContentFormComponents", "LayoutFormComponents", "BasicFormComponents", "BasicListFormComponents", "GroupPickerDataTypeComponent", "TabularFormComponent" }
                .Select(name => Assembly.Load("AppBlocks." + name)))
            .Select(a => new PackageDefinitions(a));
        var release = ReinstallFiles.Compose(foundation, Path.Combine(root, "uSync"), Path.Combine(root, "unused"),
            [], application: app, schemas: schemas);
        // Captured with the original reference-site binaries: 9f6541839619bd9974e82244bb3cdeb1ec47a3518d93496980737dae418ff5e5.
        // The new expectation was calculated from that manifest by retiring unused native data type copies,
        // adding the two owned text types, retargeting the five properties, and moving the PeoplePicker
        // grid allowance from the Pages XML into its owner’s composer (previous fingerprint ed367510964f20b6).
        // The next projection changed three original XML items: append Reports' child entries to appHostWebsite,
        // move SiteSignIn to the end of webPage's allowed templates, and keep only ReportPage on paperReport.
        // The relationship keys, child sort orders and full set of historical keys remain stable.
        // Adding PeoplePicker's anonymous access setting changes only the appPeoplePicker schema item's hash.
        // From that manifest (77952c6c…), remove appReport from the two Pages grid exports, retarget
        // the paperReport default/allowed template and insert Reports' TabularPaperReport template/key.
        Assert.Equal(new[] { "en", "fr" }, release.Manifest.RegisteredLanguages);
        Assert.Equal(226, release.Manifest.RegisteredKeys.Length);
        Assert.Equal("f8683a569019505bf4654bd5d6f570458eef48dccdb6b8f3192efedbf31d5e15", Digest(release.Manifest.RegisteredKeys));
        Assert.Equal(208, release.Manifest.Items.Length);
        Assert.Equal("d5fc47932eaeb3e8ac064b6697e2feb9bcfd77915d7f06f7d23cd7800205fbec", Digest(release.Manifest.Items));
        Assert.Equal("762956d064923d6ad610e36af8c4f1032450395b315203457b1611cd393f7e39", release.Fingerprint);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Pages_only_receives_relationships_from_selected_owners(bool reports, bool authentication)
    {
        var selection = new List<Assembly> { typeof(PagesPlugin).Assembly };
        if (reports) selection.Add(typeof(ReportsPlugin).Assembly);
        if (authentication) selection.Add(typeof(AuthenticationPlugin).Assembly);
        var release = ReinstallFiles.Compose(selection, null, Path.GetTempPath(), []);
        var website = release.Files.Single(f => f.Path == "ContentTypes/apphostwebsite.config");
        var page = release.Files.Single(f => f.Path == "ContentTypes/webpage.config");
        var websiteChildren = new List<(string, int)> { ("appHostWebsite", 5), ("webPage", 6) };
        var pageChildren = new List<(string, int)> { ("appHostWebsite", 0), ("webPage", 1) };
        if (reports)
        {
            websiteChildren.AddRange([("reportPage", 2), ("paperReport", 20)]);
            pageChildren.AddRange([("reportPage", 4), ("paperReport", 6)]);
        }
        Assert.Equal(websiteChildren, Children(website.Xml));
        Assert.Equal(pageChildren, Children(page.Xml));
        Assert.Equal(authentication ? ["WebPage", "AppBlocks", "AppMemberPage", "SiteSignIn"]
            : new[] { "WebPage", "AppBlocks", "AppMemberPage" }, Templates(page.Xml));
        Assert.Equal(release.Fingerprint, ReinstallFiles.Compose(selection.AsEnumerable().Reverse().ToArray(),
            null, Path.GetTempPath(), []).Fingerprint);

        // Unmanaged sites fill their working folder directly from embedded files.
        var working = Directory.CreateTempSubdirectory("apphost-relationship-");
        try
        {
            ReinstallFiles.EnsureWorkingCopy(selection, working.FullName, null, NullLogger.Instance, []);
            foreach (var contentType in new[] { website, page })
                Assert.True(XNode.DeepEquals(contentType.Xml, XElement.Load(Path.Combine(working.FullName, contentType.Path))));
        }
        finally { working.Delete(true); }
    }

    [Fact]
    public void Ordinary_libraries_fill_missing_items_without_registering_relationships()
    {
        var pages = typeof(PagesPlugin).Assembly;
        var reports = typeof(ReportsPlugin).Assembly;
        var auth = typeof(AuthenticationPlugin).Assembly;
        var release = ReinstallFiles.Compose([pages], null, Path.GetTempPath(), [reports, auth]);
        var page = release.Files.Single(f => f.Path == "ContentTypes/webpage.config").Xml;
        Assert.Equal([("appHostWebsite", 0), ("webPage", 1)], Children(page));
        Assert.Equal(["WebPage", "AppBlocks", "AppMemberPage"], Templates(page));
        Assert.Contains(release.Files, f => f.Path == "Templates/sitesignin.config");
        Assert.Equal(["TabularPaperReport"], Templates(release.Files.Single(f => f.Path == "ContentTypes/paperreport.config").Xml));

        var ownersWithoutPages = ReinstallFiles.Compose([reports, auth], null, Path.GetTempPath(), []);
        Assert.DoesNotContain(ownersWithoutPages.Files, f => f.Item.Kind == "ContentType" && f.Item.Alias is "webPage" or "appHostWebsite");

        var project = Directory.CreateTempSubdirectory("apphost-relationship-host-");
        try
        {
            var authored = new XElement(page);
            authored.Element("Info")!.SetElementValue("Name", "Host page");
            Directory.CreateDirectory(Path.Combine(project.FullName, "ContentTypes"));
            authored.Save(Path.Combine(project.FullName, "ContentTypes", "webpage.config"));
            var withHost = ReinstallFiles.Compose([reports, auth], project.FullName, Path.Combine(project.FullName, "working"), [pages]);
            Assert.True(XNode.DeepEquals(authored, withHost.Files.Single(f => f.Path == "ContentTypes/webpage.config").Xml));
            var filledWebsite = withHost.Files.Single(f => f.Path == "ContentTypes/apphostwebsite.config").Xml;
            Assert.Equal([("appHostWebsite", 5), ("webPage", 6)], Children(filledWebsite));
        }
        finally { project.Delete(true); }
    }

    private static (string, int)[] Children(XElement type) => type.Element("Structure")!.Elements("ContentType")
        .Select(child => (child.Value, (int)child.Attribute("SortOrder")!)).ToArray();

    private static string[] Templates(XElement type) => type.Element("Info")!.Element("AllowedTemplates")!
        .Elements("Template").Select(template => template.Value).ToArray();

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
