using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Hosting;
using uSync.BackOffice.Legacy.Migrators;
using uSync.BackOffice;
using uSync.Core;
using File = System.IO.File;

namespace UmbracoAppHost.Reinstall.Tests;

[Collection("Umbraco hosts")]
public sealed class ReinstallFilesTests
{
    [Fact]
    public async Task A_replaced_file_waits_for_a_reader_to_let_go()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("apphost-replace-");
        try
        {
            var (target, temporary) = (Path.Combine(folder.FullName, "state.json"), Path.Combine(folder.FullName, "state.json.tmp"));
            await File.WriteAllTextAsync(target, "old", ct);
            await File.WriteAllTextAsync(temporary, "new", ct);
            Task replacing;
            using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                replacing = Task.Run(() => FileReplacement.Move(temporary, target), ct);
                await Task.Delay(300, ct);
            }
            await replacing;
            Assert.Equal("new", await File.ReadAllTextAsync(target, ct));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task A_project_change_to_a_shared_type_uses_the_native_uSync_merge_on_a_prefilled_new_site()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly },
            TestContext.Current.CancellationToken);
        using var scope = site.App.Services.CreateScope();
        var tracker = ReinstallFiles.Tracker(scope.ServiceProvider, "ContentTypes");
        Assert.NotNull(tracker);
        var root = Directory.CreateTempSubdirectory("apphost-merge-");
        try
        {
            var project = Path.Combine(root.FullName, "project");
            var working = Path.Combine(root.FullName, "working");
            var host = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, working, []);
            var item = host.Files.Single(f => f.Path.Equals("ContentTypes/webpagecontent.config", StringComparison.OrdinalIgnoreCase));
            var generic = item.Xml.Element("GenericProperties")!;
            var old = new XElement(item.Xml);
            // The next AppHost release supplies one additional property, independently of the application's addition.
            var introduced = generic.Elements().Last();
            old.Element("GenericProperties")!.Elements().Last().Remove();
            var local = new XElement(old);
            var extra = new XElement(introduced);
            extra.SetElementValue("Key", Guid.NewGuid());
            extra.SetElementValue("Alias", "applicationProperty");
            local.Element("GenericProperties")!.Add(extra);
            var delta = tracker.GetDifferences([old, local]);
            Assert.NotNull(delta);
            Directory.CreateDirectory(Path.Combine(project, "ContentTypes"));
            delta.Save(Path.Combine(project, item.Path));
            var merged = ReinstallFiles.Compose(ReferenceFoundation.Libraries, project, working, [], _ => tracker);
            ReinstallFiles.SeedWorkingCopy(host, working);
            ReinstallFiles.SeedWorkingCopy(merged, working);
            var combined = XElement.Load(Path.Combine(working, item.Path)).Element("GenericProperties")!.Elements()
                .Select(p => p.Element("Alias")?.Value).ToArray();
            Assert.Contains("applicationProperty", combined);
            Assert.Contains(introduced.Element("Alias")!.Value, combined);
            // capture-usync also accepts a full ordinary uSync export as the project contribution.
            local.Save(Path.Combine(project, item.Path));
            var full = ReinstallFiles.Compose(ReferenceFoundation.Libraries, project, working, [], _ => tracker).Files.Single(f => f.Item.Key == item.Item.Key);
            var fullAliases = full.Xml.Element("GenericProperties")!.Elements().Select(p => p.Element("Alias")?.Value);
            Assert.Contains("applicationProperty", fullAliases);
            Assert.Contains(introduced.Element("Alias")!.Value, fullAliases);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task An_orphan_subtree_is_recycled_and_a_retired_types_failed_export_is_preserved()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly }, ct);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var contents = services.GetRequiredService<IContentService>();
        var types = services.GetRequiredService<IContentTypeService>();
        var type = new ContentType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root) { Alias = "orphanFixture", Name = "Orphan fixture", AllowedAsRoot = true };
        Assert.True((await types.CreateAsync(type, Constants.Security.SuperUserKey)).Success);
        var parent = contents.Create("Moved under root by uSync", Constants.System.Root, type.Alias);
        Assert.True(contents.Save(parent).Success);
        var child = contents.Create("Child", parent.Id, type.Alias);
        Assert.True(contents.Save(child).Success);
        var missing = Guid.NewGuid();
        var shipped = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, site.USyncFolder, []).Manifest;
        var monitor = services.GetRequiredService<ReinstallImportMonitor>();
        monitor.Begin();
        Assert.Throws<InvalidOperationException>(() => monitor.Verify(shipped));
        monitor.Begin();
        await monitor.HandleAsync(new uSyncImportCompletedNotification([new() { Key = missing, Change = ChangeType.ImportFail }], "All"), ct);
        Assert.Single(monitor.Verify(shipped));
        monitor.Begin();
        await monitor.HandleAsync(new uSyncImportCompletedNotification([new() { Key = shipped.RegisteredKeys.First(), Name = "Shipped failure", Change = ChangeType.ImportFail }], "All"), ct);
        Assert.Contains("Shipped failure", Assert.Throws<InvalidOperationException>(() => monitor.Verify(shipped)).Message);
        var folder = Directory.CreateDirectory(Path.Combine(site.InstanceRoot, "tidy", "uSync")).FullName;
        var content = Directory.CreateDirectory(Path.Combine(folder, "Content")).FullName;
        var rejected = new XElement("Content", new XAttribute("Key", missing));
        rejected.Save(Path.Combine(content, "retired.config"));
        new XElement("Content", new XAttribute("Key", parent.Key), new XElement("Info", new XElement("Parent", new XAttribute("Key", Guid.NewGuid()))))
            .Save(Path.Combine(content, "orphan.config"));
        var report = await ReinstallFiles.TidyAsync(contents, services.GetRequiredService<IEntityService>(), folder, shipped,
            new([], [], [], [], [], [], [], [], [], [], [], []), ct, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        Assert.True(contents.GetById(parent.Key)!.Trashed);
        Assert.True(contents.GetById(child.Key)!.Trashed);
        Assert.False(File.Exists(Path.Combine(content, "retired.config")));
        Assert.True(XNode.DeepEquals(rejected, XElement.Load(Path.Combine(Path.GetDirectoryName(folder)!, Assert.Single(report.SetAside)))));
    }

    [Fact]
    public async Task Inspection_and_staging_keep_site_files_and_apply_the_release_to_the_items_it_owns()
    {
        var root = Directory.CreateTempSubdirectory("apphost-stage-");
        try
        {
            var app = Path.Combine(root.FullName, "application");
            var working = Path.Combine(root.FullName, "working");
            static void Put(string folder, string path, string kind, Guid key, string alias, string? value = null)
            {
                var target = Path.Combine(folder, path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                new XElement(kind, new XAttribute("Key", key), new XAttribute("Alias", alias), new XElement("Value", value)).Save(target);
            }
            var retained = Guid.NewGuid();
            var changed = Guid.NewGuid();
            var deleted = Guid.NewGuid();
            var added = Guid.NewGuid();
            var retiredElement = Guid.NewGuid();
            var retiredParent = Guid.NewGuid();
            var retiredType = Guid.NewGuid();
            var user = Guid.NewGuid();
            var orphan = Guid.NewGuid();
            var aside = Guid.NewGuid();
            foreach (var key in new[] { retained, changed, deleted, added })
                Put(app, $"Element/{key}.config", "Element", key, "Shared links", "shipped");
            Put(app, "Content/clash.config", "Content", Guid.NewGuid(), "New app page");
            var release = ReinstallFiles.Compose(ReferenceFoundation.Libraries, app, working, []);
            var historicalPage = Guid.NewGuid();
            var historicalElement = Guid.NewGuid();
            var previousLedgerKey = Guid.NewGuid();
            var installerNode = Guid.NewGuid();
            release = release with { Manifest = release.Manifest with {
                RegisteredKeys = [.. release.Manifest.RegisteredKeys, historicalPage, historicalElement]
            } };
            var current = release.Manifest;
            var prior = current with {
                Items = [..current.Items.Where(i => i.Key != added).Select(i => i.Key == changed ? i with { Hash = "old" } : i),
                    new ReinstallFiles.Item("Element", retiredElement, "Retired Library item", "old"),
                    new ReinstallFiles.Item("Content", retiredParent, "Retired", "old"),
                    new ReinstallFiles.Item("ContentType", retiredType, "oldType", "old")],
                RegisteredKeys = [..current.RegisteredKeys, retiredParent, retiredType, retiredElement, previousLedgerKey]
            };
            Put(working, "Content/clash.config", "Content", user, "User's page");
            Put(working, "Content/historical.config", "Content", historicalPage, "Local page with a historical key");
            Put(working, "Element/historical.config", "Element", historicalElement, "Local Library item with a historical key", "local");
            Put(working, "Content/previous-ledger.config", "Content", previousLedgerKey, "Former participant's page");
            Put(working, "Content/installer.config", "Content", installerNode, "Installer's page");
            Put(working, "Element/site.config", "Element", Guid.NewGuid(), "Site's Library item", "local");
            Put(working, "ContentTypes/site.config", "ContentType", Guid.NewGuid(), "siteType");
            var siteFiles = new[] { "Content/clash.config", "Element/site.config", "ContentTypes/site.config" }
                .ToDictionary(path => path, path => File.ReadAllBytes(Path.Combine(working, path)));
            Put(working, "Content/orphan.config", "Content", orphan, "Orphan");
            Put(working, "Content/aside.config", "Content", aside, "Old type");
            Put(working, "Content/old-parent.config", "Content", retiredParent, "Retired");
            Put(working, "ContentTypes/old.config", "ContentType", retiredType, "oldType");
            Put(working, "Element/local.config", "Element", retained, "Shared links", "local");
            Put(working, "Element/changed.config", "Element", changed, "Shared links", "local");
            Put(working, "Element/retired.config", "Element", retiredElement, "Retired Library item");
            Put(working, "Element/before-rename.config", "Element", changed, "Old name", "obsolete local copy");
            await using var db = new SqliteConnection("Data Source=:memory:");
            await db.OpenAsync(TestContext.Current.CancellationToken);
            using (var command = db.CreateCommand())
            {
                command.CommandText = """
                    CREATE TABLE umbracoNode(id INTEGER,uniqueId TEXT,text TEXT,nodeObjectType TEXT,parentId INTEGER,trashed INTEGER);
                    CREATE TABLE umbracoContent(nodeId INTEGER,contentTypeId INTEGER);
                    CREATE TABLE cmsContentType(nodeId INTEGER,alias TEXT);
                    CREATE TABLE umbracoKeyValue([key] TEXT);
                    """;
                command.ExecuteNonQuery();
            }
            void Node(int id, Guid key, UmbracoObjectTypes kind, int parent, int type)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = "INSERT INTO umbracoNode VALUES($id,$key,$label,$kind,$parent,0); INSERT INTO umbracoContent VALUES($id,$type)";
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$key", key.ToString());
                cmd.Parameters.AddWithValue("$label", "Node " + id);
                cmd.Parameters.AddWithValue("$kind", kind.GetGuid().ToString());
                cmd.Parameters.AddWithValue("$parent", parent);
                cmd.Parameters.AddWithValue("$type", type);
                cmd.ExecuteNonQuery();
            }
            Node(100, Guid.NewGuid(), UmbracoObjectTypes.DocumentType, -1, 0);
            Node(101, retiredType, UmbracoObjectTypes.DocumentType, -1, 0);
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO cmsContentType VALUES(100,'page'),(101,'oldType')";
                cmd.ExecuteNonQuery();
            }
            Node(1, user, UmbracoObjectTypes.Document, -1, 100);
            Node(2, retiredParent, UmbracoObjectTypes.Document, -1, 100);
            Node(3, orphan, UmbracoObjectTypes.Document, 2, 100);
            Node(4, aside, UmbracoObjectTypes.Document, -1, 101);
            Node(5, retained, UmbracoObjectTypes.Element, -1, 100);
            Node(6, changed, UmbracoObjectTypes.Element, -1, 100);
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO umbracoKeyValue VALUES($key)";
                cmd.Parameters.AddWithValue("$key", $"AppBlocks:OwnedNode:{installerNode}");
                cmd.ExecuteNonQuery();
            }
            var rc1 = ReinstallFiles.InspectFolder(working, release, null);
            Assert.Contains("Content/historical.config", rc1.Remove);
            Assert.Contains("Element/historical.config", rc1.Remove);
            var plan = await ReinstallFiles.InspectAsync(db, working, release, prior, TestContext.Current.CancellationToken);
            Assert.Empty(plan.Problems);
            var library = plan.Library.ToDictionary(i => i.Key);
            Assert.Equal(ReinstallFiles.LibraryChange.Added, library[added].Change);
            Assert.Equal(ReinstallFiles.LibraryChange.Changed, library[changed].Change);
            Assert.Equal(ReinstallFiles.LibraryChange.Retired, library[retiredElement].Change);
            Assert.Equal(ReinstallFiles.LibraryChange.Unchanged, library[retained].Change);
            Assert.True(library[retained].ExistsOnSite);
            Assert.False(library[deleted].ExistsOnSite);
            ReinstallFiles.Stage(working, release, plan);
            ReinstallFiles.Stage(working, release, plan);
            Assert.Equal("User's page", (string?)XElement.Load(Path.Combine(working, "Content/clash.config")).Attribute("Alias"));
            Assert.Single(Directory.EnumerateFiles(Path.Combine(working, "Content"), "clash_*.config"));
            Assert.False(File.Exists(Path.Combine(working, "Content/old-parent.config")));
            Assert.Equal("local", XElement.Load(Path.Combine(working, "Element/local.config")).Element("Value")?.Value);
            Assert.Equal("shipped", XElement.Load(Path.Combine(working, $"Element/{changed}.config")).Element("Value")?.Value);
            Assert.False(File.Exists(Path.Combine(working, $"Element/{deleted}.config")));
            Assert.True(File.Exists(Path.Combine(working, $"Element/{added}.config")));
            Assert.False(File.Exists(Path.Combine(working, "Element/retired.config")));
            Assert.False(File.Exists(Path.Combine(working, "Content/historical.config")));
            Assert.False(File.Exists(Path.Combine(working, "Element/historical.config")));
            Assert.False(File.Exists(Path.Combine(working, "Content/previous-ledger.config")));
            Assert.False(File.Exists(Path.Combine(working, "Content/installer.config")));
            Assert.False(File.Exists(Path.Combine(working, "Element/before-rename.config")));
            Put(working, "Element/historical.config", "Element", historicalElement, "Stale Library export");
            var retry = ReinstallFiles.InspectFolder(working, release, current);
            ReinstallFiles.Stage(working, release, retry);
            Assert.DoesNotContain(retry.Install.Values, path => retry.Remove.Contains(path));
            Assert.False(File.Exists(Path.Combine(working, "Element/historical.config")));
            foreach (var (path, bytes) in siteFiles)
            {
                Assert.Contains(path, plan.Keep);
                Assert.Contains(path, retry.Keep);
                Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(working, path)));
            }
            File.Delete(Path.Combine(working, "Element/local.config"));
            Put(working, "Content/duplicate.config", "Content", user, "User's page");
            var invalid = await ReinstallFiles.InspectAsync(db, working, release, prior, TestContext.Current.CancellationToken);
            Assert.Contains(invalid.Problems, p => p.Contains(retained.ToString()) && p.Contains("Missing"));
            Assert.Contains(invalid.Problems, p => p.Contains(user.ToString()) && p.Contains("Multiple"));
            Assert.Throws<InvalidOperationException>(() => ReinstallFiles.Stage(working, release, invalid));
        }
        finally { root.Delete(true); }
    }

    /// <summary>Umbraco 18 left "multiple" out of a picker that holds one value, and uSync's import takes such a file for a picker that holds many.</summary>
    [Fact]
    public void An_export_that_Umbraco_18_wrote_keeps_its_pickers_for_one_value()
    {
        var root = Directory.CreateTempSubdirectory("apphost-single-editors-");
        try
        {
            var working = root.FullName;
            void Write(string name, string editor, string config)
            {
                Directory.CreateDirectory(Path.Combine(working, "DataTypes"));
                new XElement("DataType", new XAttribute("Key", Guid.NewGuid()), new XAttribute("Alias", name),
                    new XElement("Info", new XElement("Name", name), new XElement("EditorAlias", editor)), new XElement("Config", new XCData(config)))
                    .Save(Path.Combine(working, "DataTypes", name + ".config"));
            }
            string Editor(string name) => XElement.Load(Path.Combine(working, "DataTypes", name + ".config")).Element("Info")!.Element("EditorAlias")!.Value;
            void Export(string marker)
            {
                File.WriteAllText(Path.Combine(working, "usync.config"), marker);
                Write("one", "Umbraco.MediaPicker3", "{}");
                Write("many", "Umbraco.MediaPicker3", """{ "multiple": true }""");
                Write("choice", "Umbraco.DropDown.Flexible", "{}");
                Write("nodes", "Umbraco.MultiNodeTreePicker", "{}");
            }
            var release = ReinstallFiles.Compose([], null, working, []);
            var migrators = typeof(ISyncLegacyMigrator).Assembly.GetTypes()
                .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(ISyncLegacyMigrator)))
                .Select(type => (ISyncLegacyMigrator)Activator.CreateInstance(type, nonPublic: true)!).ToArray();
            void Stage() => ReinstallFiles.Stage(working, release, ReinstallFiles.InspectFolder(working, release, null), migrators);

            Export("""<uSync version="18.3.5.0" />""");
            Stage();
            Assert.Equal(["Umbraco.MediaPicker.Single", "Umbraco.MediaPicker3", "Umbraco.DropDown.Single", "Umbraco.MultiNodeTreePicker"],
                new[] { "one", "many", "choice", "nodes" }.Select(Editor));

            // The marker now says 19, whose own pickers for many values have no "multiple" either.
            var marker = File.ReadAllText(Path.Combine(working, "usync.config"));
            Export(marker);
            Stage();
            Assert.Equal("Umbraco.MediaPicker3", Editor("one"));
            Assert.Equal("Umbraco.DropDown.Flexible", Editor("choice"));
        }
        finally { root.Delete(true); }
    }

    /// <summary>The release is put together before a site's export is rewritten, so what it cannot tell apart has to stop it.</summary>
    [Fact]
    public void A_host_export_that_repeats_a_key_or_changes_a_shipped_item_without_a_merge_is_refused()
    {
        var root = Directory.CreateTempSubdirectory("apphost-compose-");
        try
        {
            var working = Path.Combine(root.FullName, "working");
            var shipped = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, working, []);
            var item = shipped.Files.Single(f => f.Path.Equals("ContentTypes/webpagecontent.config", StringComparison.OrdinalIgnoreCase));

            var repeated = Path.Combine(root.FullName, "repeated");
            var key = Guid.NewGuid();
            Save(repeated, "Dictionary/one.config", new XElement("Dictionary", new XAttribute("Key", key), new XAttribute("Alias", "one")));
            Save(repeated, "Dictionary/two.config", new XElement("Dictionary", new XAttribute("Key", key), new XAttribute("Alias", "two")));
            Assert.Contains("Duplicate shipped uSync identity " + key, Refusal(repeated));

            // The key of a content type the host ships, on another kind of item.
            var reused = Path.Combine(root.FullName, "reused");
            Save(reused, "Dictionary/reused.config", new XElement("Dictionary", new XAttribute("Key", item.Item.Key), new XAttribute("Alias", "reused")));
            Assert.Contains($"The uSync key {item.Item.Key} is shared by ContentType and Dictionary", Refusal(reused));

            // The shipped content type itself: an identical copy changes nothing, and a changed one has to be merged by uSync.
            var copied = Path.Combine(root.FullName, "copied");
            Save(copied, item.Path, new XElement(item.Xml));
            Assert.Equal(shipped.Fingerprint, ReinstallFiles.Compose(ReferenceFoundation.Libraries, copied, working, []).Fingerprint);
            var changed = new XElement(item.Xml);
            changed.Add(new XElement("HostNote", "changed by the host"));
            Save(copied, item.Path, changed);
            Assert.Contains("No uSync merge tracker is available for ContentTypes", Refusal(copied));

            string Refusal(string export)
                => Assert.Throws<InvalidDataException>(() => ReinstallFiles.Compose(ReferenceFoundation.Libraries, export, working, [])).Message;
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Inspection_stops_at_a_working_file_without_a_key_a_delete_marker_for_a_live_item_and_a_language_exported_twice()
    {
        var root = Directory.CreateTempSubdirectory("apphost-inspect-");
        try
        {
            var working = Path.Combine(root.FullName, "working");
            var release = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, working, []);
            var live = Guid.NewGuid();
            Save(working, "Content/live.config", new XElement("Content", new XAttribute("Key", live), new XAttribute("Alias", "Live page")));
            Save(working, "Content/gone.config", new XElement("Empty", new XAttribute("Key", Guid.NewGuid()), new XAttribute("Change", "Delete")));
            Assert.Empty(ReinstallFiles.InspectFolder(working, release, null).Problems);

            // The site's own page still exists, so a marker that would delete it on import is not the site's intent.
            Save(working, "Content/live-marker.config", new XElement("Empty", new XAttribute("Key", live), new XAttribute("Change", "Delete")));
            var marked = ReinstallFiles.InspectFolder(working, release, null);
            Assert.Contains("Content/live-marker.config", Assert.Single(marked.Problems));
            Assert.Contains(live.ToString(), Assert.Single(marked.Problems));
            Assert.Throws<InvalidOperationException>(() => ReinstallFiles.Stage(working, release, marked));
            File.Delete(Path.Combine(working, "Content/live-marker.config"));

            // A language is known by its ISO code, whatever the two files' keys and casing say.
            Save(working, "Languages/de-de.config", new XElement("Language", new XAttribute("Key", Guid.NewGuid()), new XElement("IsoCode", "de-DE")));
            Assert.Empty(ReinstallFiles.InspectFolder(working, release, null).Problems);
            Save(working, "Languages/german.config", new XElement("Language", new XAttribute("Key", Guid.NewGuid()), new XElement("IsoCode", "de-de")));
            var twice = Assert.Single(ReinstallFiles.InspectFolder(working, release, null).Problems);
            Assert.Contains("Multiple uSync files for language de-DE", twice, StringComparison.OrdinalIgnoreCase);
            File.Delete(Path.Combine(working, "Languages/german.config"));

            Save(working, "Content/keyless.config", new XElement("Content", new XAttribute("Alias", "No key")));
            Assert.Contains("Content/keyless.config", Assert.Throws<InvalidDataException>(() => ReinstallFiles.InspectFolder(working, release, null)).Message);
        }
        finally { root.Delete(true); }
    }

    private static void Save(string folder, string path, XElement xml)
    {
        var target = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        xml.Save(target);
    }
}
