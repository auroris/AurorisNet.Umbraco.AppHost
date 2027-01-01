using UmbracoAppHost.Themes;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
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
        var foundation = ReferenceFoundation.Libraries;
        var app = typeof(Program).Assembly;
        var root = TestSite.FindProjectFolder(app)!;
        // Every bundled AppBlocks project that ships its own definitions, as the reference site composes them.
        var schemas = foundation.Where(a => ReinstallFiles.HasEmbeddedDirectory(a, "Schema")).Concat(BundledAppBlocks.Schemas.Select(a => new ThemeLibrary(a)))
            .Select(a => new HostPackageDefinitions(a));
        var siteOwned = new SiteOwnedDefinition[] {
            new(Guid.Parse("97b36051-4abe-e750-6667-9cb7ee6a9a99"), "DataTypes/ApplicationApplicationBlocks.config"),
            new(Guid.Parse("d37dd9c4-23b9-4299-ae83-5bf6a943a842"), "ContentTypes/paperreport.config"),
        };
        var release = ReinstallFiles.Compose(foundation, Path.Combine(root, "uSync"), Path.Combine(root, "unused"),
            [], application: app, definitions: new(schemas, siteOwned));
        var host = ReinstallFiles.Compose(foundation, Path.Combine(root, "uSync"), Path.Combine(root, "unused"),
            [], application: app, definitions: new(schemas.Where(p => foundation.Contains(p.Library)), siteOwned));
        Assert.Equal(host.Fingerprint, release.Fingerprint);
        Assert.Equal(new[] { "en", "fr" }, release.Manifest.RegisteredLanguages);
        Assert.DoesNotContain(release.Manifest.Items, item => item.Alias == "appForm");
        Assert.Contains(release.Manifest.Items, item => item.Alias == "appPeoplePicker");
        Assert.Contains(release.Manifest.Items, item => item.Alias == "appPageLinkCard");
        Assert.Equal(152, release.Manifest.RegisteredKeys.Length);
        Assert.Equal("39b73e29de482ce6e5d74003d0998b25a734bb23bc95038b3339314afa10d57e", Digest(release.Manifest.RegisteredKeys));
        Assert.Equal(131, release.Manifest.Items.Length);
        Assert.Equal("05df1e69886fcbc2efb569a92cc74195282479298b6f7aaf45b7ccab0eec0211", Digest(release.Manifest.Items));
        Assert.Equal("f372e3e8beac78d61f3b20f84af65e53ac6d5b42ca643f6b03f2ad9d2f052a08", release.Fingerprint);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Pages_only_receives_relationships_from_selected_owners(bool reports, bool authentication)
    {
        var selection = new List<ThemeLibrary> { ThemeLibrary.For(typeof(PagesPlugin)) };
        if (reports) selection.Add(ThemeLibrary.For(typeof(ReportsPlugin)));
        if (authentication) selection.Add(ThemeLibrary.For(typeof(AuthenticationPlugin)));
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
    public void Ordinary_libraries_fill_missing_items_and_add_their_relationships()
    {
        var pages = ThemeLibrary.For(typeof(PagesPlugin));
        var reports = ThemeLibrary.For(typeof(ReportsPlugin));
        var auth = ThemeLibrary.For(typeof(AuthenticationPlugin));
        var release = ReinstallFiles.Compose([pages], null, Path.GetTempPath(), [reports, auth]);
        var page = release.Files.Single(f => f.Path == "ContentTypes/webpage.config").Xml;
        Assert.Equal([("appHostWebsite", 0), ("webPage", 1), ("reportPage", 4), ("paperReport", 6)], Children(page));
        Assert.Equal(["WebPage", "AppBlocks", "AppMemberPage", "SiteSignIn"], Templates(page));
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
            Assert.Equal([("appHostWebsite", 5), ("webPage", 6), ("reportPage", 2), ("paperReport", 20)], Children(filledWebsite));
        }
        finally { project.Delete(true); }
    }

    [Fact]
    public void A_relationship_can_add_a_composition()
    {
        var type = XElement.Parse("""<ContentType Key="da40d5c2-20a6-818d-ede6-4f163902239d" Alias="webPage"><Info><Compositions /><AllowedTemplates /></Info><Structure /></ContentType>""");
        var fragment = XElement.Parse("""<ContentType Key="da40d5c2-20a6-818d-ede6-4f163902239d"><Info><Compositions><Composition Key="9a3f2b0c-7d41-4f0e-9f57-0d8b5b1c2a11">siteExtras</Composition></Compositions></Info></ContentType>""");
        var merged = ContentTypeRelationships.Of(fragment).Apply(type);
        Assert.Equal("siteExtras", Assert.Single(merged.Element("Info")!.Element("Compositions")!.Elements()).Value);
        Assert.Empty(type.Element("Info")!.Element("Compositions")!.Elements());
    }

    private static (string, int)[] Children(XElement type) => type.Element("Structure")!.Elements("ContentType")
        .Select(child => (child.Value, (int)child.Attribute("SortOrder")!)).ToArray();

    private static string[] Templates(XElement type) => type.Element("Info")!.Element("AllowedTemplates")!
        .Elements("Template").Select(template => template.Value).ToArray();

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
