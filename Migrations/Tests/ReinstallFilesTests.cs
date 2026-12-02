using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Hosting;
using uSync.BackOffice;
using uSync.Core;
using File = System.IO.File;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class ReinstallFilesTests
{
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
            var host = ReinstallFiles.Compose(null, working, []);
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
            var merged = ReinstallFiles.Compose(project, working, [], _ => tracker);
            ReinstallFiles.SeedWorkingCopy(host, working);
            ReinstallFiles.SeedWorkingCopy(merged, working);
            var combined = XElement.Load(Path.Combine(working, item.Path)).Element("GenericProperties")!.Elements()
                .Select(p => p.Element("Alias")?.Value).ToArray();
            Assert.Contains("applicationProperty", combined);
            Assert.Contains(introduced.Element("Alias")!.Value, combined);
            // capture-usync also accepts a full ordinary uSync export as the project contribution.
            local.Save(Path.Combine(project, item.Path));
            var full = ReinstallFiles.Compose(project, working, [], _ => tracker).Files.Single(f => f.Item.Key == item.Item.Key);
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
        var item = new ReinstallFiles.MoveAside(Guid.NewGuid(), "Content/retired.config", Guid.NewGuid(), "retiredFixture");
        var plan = new ReinstallFiles.Plan([], [], [], [], [], [parent.Key], [item], []);
        var monitor = new ReinstallImportMonitor();
        monitor.Begin();
        Assert.Throws<InvalidOperationException>(() => monitor.Verify(plan));
        monitor.Begin();
        await monitor.HandleAsync(new uSyncImportCompletedNotification([new() { Key = item.Key, Change = ChangeType.ImportFail }], "All"), ct);
        monitor.Verify(plan);
        monitor.Begin();
        await monitor.HandleAsync(new uSyncImportCompletedNotification([new() { Key = Guid.NewGuid(), Name = "Shipped failure", Change = ChangeType.ImportFail }], "All"), ct);
        Assert.Contains("Shipped failure", Assert.Throws<InvalidOperationException>(() => monitor.Verify(plan)).Message);
        var folder = Path.Combine(site.InstanceRoot, "uSync");
        var journal = Path.Combine(site.InstanceRoot, ".apphost", "upgrade", "test");
        Directory.CreateDirectory(Path.Combine(folder, "Content"));
        var rejected = new XElement("Content", new XAttribute("Key", item.Key));
        rejected.Save(Path.Combine(folder, item.File));
        await ReinstallFiles.TidyAsync(contents, types, folder, journal, plan, ct);
        Assert.True(contents.GetById(parent.Key)!.Trashed);
        Assert.True(contents.GetById(child.Key)!.Trashed);
        Assert.False(File.Exists(Path.Combine(folder, item.File)));
        Assert.True(XNode.DeepEquals(rejected, XElement.Load(Path.Combine(site.InstanceRoot, "uSync-set-aside", item.File))));
        Assert.Contains(item.File.Split('/')[1], File.ReadAllText(Path.Combine(journal, "content-restore.json")));
    }

    [Fact]
    public async Task Inspection_and_staging_keep_site_files_and_apply_the_release_to_the_items_it_owns()
    {
        var root = Directory.CreateTempSubdirectory("apphost-stage-");
        try
        {
            var app = Path.Combine(root.FullName, "application");
            var working = Path.Combine(root.FullName, "working");
            var next = Path.Combine(root.FullName, "next");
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
            var release = ReinstallFiles.Compose(app, working, []);
            var current = release.Manifest;
            var prior = current with {
                Items = [..current.Items.Where(i => i.Key != added).Select(i => i.Key == changed ? i with { Hash = "old" } : i),
                    new ReinstallFiles.Item("Element", retiredElement, "Retired Library item", "old")],
                RegisteredKeys = [..current.RegisteredKeys, retiredParent, retiredType, retiredElement]
            };
            Put(working, "Content/clash.config", "Content", user, "User's page");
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
            var plan = await ReinstallFiles.InspectAsync(db, working, release, prior, TestContext.Current.CancellationToken);
            Assert.Empty(plan.Problems);
            Assert.Equal([orphan], plan.RecycleKeys);
            Assert.Equal([aside], plan.SetAsideKeys);
            var library = plan.Library.ToDictionary(i => i.Key);
            Assert.Equal(ReinstallFiles.LibraryChange.Added, library[added].Change);
            Assert.Equal(ReinstallFiles.LibraryChange.Changed, library[changed].Change);
            Assert.Equal(ReinstallFiles.LibraryChange.Retired, library[retiredElement].Change);
            Assert.Equal(ReinstallFiles.LibraryChange.Unchanged, library[retained].Change);
            Assert.True(library[retained].ExistsOnSite);
            Assert.False(library[deleted].ExistsOnSite);
            ReinstallFiles.Stage(working, next, release, plan);
            Assert.Equal("User's page", (string?)XElement.Load(Path.Combine(next, "Content/clash.config")).Attribute("Alias"));
            Assert.Single(Directory.EnumerateFiles(Path.Combine(next, "Content"), "clash_*.config"));
            Assert.False(File.Exists(Path.Combine(next, "Content/old-parent.config")));
            Assert.Equal("local", XElement.Load(Path.Combine(next, "Element/local.config")).Element("Value")?.Value);
            Assert.Equal("shipped", XElement.Load(Path.Combine(next, $"Element/{changed}.config")).Element("Value")?.Value);
            Assert.False(File.Exists(Path.Combine(next, $"Element/{deleted}.config")));
            Assert.True(File.Exists(Path.Combine(next, $"Element/{added}.config")));
            Assert.False(File.Exists(Path.Combine(next, "Element/retired.config")));
            File.Delete(Path.Combine(working, "Element/local.config"));
            Put(working, "Content/duplicate.config", "Content", user, "User's page");
            var invalid = await ReinstallFiles.InspectAsync(db, working, release, prior, TestContext.Current.CancellationToken);
            Assert.Contains(invalid.Problems, p => p.Contains(retained.ToString()) && p.Contains("Missing"));
            Assert.Contains(invalid.Problems, p => p.Contains(user.ToString()) && p.Contains("Multiple"));
            Assert.Throws<InvalidOperationException>(() => ReinstallFiles.Stage(working, Path.Combine(root.FullName, "blocked"), release, invalid));
        }
        finally { root.Delete(true); }
    }
}
