using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;
using UmbracoAppHost.Hosting;
using uSync.BackOffice;
using uSync.BackOffice.SyncHandlers.Models;
using File = System.IO.File;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
[OwnInstall]
public sealed class SiteContentReinstallTests
{
    [Fact]
    public async Task A_failed_item_in_a_real_first_boot_import_prevents_recording_the_release()
    {
        var temp = Directory.CreateTempSubdirectory("apphost-failed-content-");
        try
        {
            var project = Path.Combine(temp.FullName, "project");
            Directory.CreateDirectory(Path.Combine(project, "Content"));
            var host = ReinstallFiles.Compose(null, Path.Combine(temp.FullName, "unused"), []);
            var bad = RootPage(host.Files.Single(f => f.Path == "Content/data-sources.config").Xml,
                Guid.NewGuid(), "Item with missing type", "unavailableDocType");
            bad.Save(Path.Combine(project, "Content", "bad-item.config"));
            var error = await Assert.ThrowsAnyAsync<Exception>(() => TestSite.StartAsync(new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = temp.FullName,
                Settings = { [USyncFiles.HostExportSetting] = project },
            }, TestContext.Current.CancellationToken));
            Assert.Contains("uSync could not restore the site", error.ToString());
            Assert.Contains("bad-item.config", error.ToString());
            Assert.False(File.Exists(Path.Combine(temp.FullName, "instance", ".apphost", "installed-release.json")));
        }
        finally { DeleteTestSite(temp); }
    }

    [Fact]
    public Task Sqlite_reinstall_matches_the_new_release_and_recovers_site_content() => RoundTrip();

    [LocalDbFact]
    public async Task Sql_server_reinstall_matches_the_new_release_and_recovers_site_content()
    {
        const string server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Connect Timeout=90;TrustServerCertificate=true;Pooling=false";
        var databases = new List<string>();
        using var master = new SqlConnection(server + ";Database=master");
        master.Open();
        using var command = master.CreateCommand();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var name = "apphost_content_" + Guid.NewGuid().ToString("N");
                command.CommandText = $"CREATE DATABASE [{name}]";
                command.ExecuteNonQuery();
                databases.Add(name);
            }
            await RoundTrip(server + ";Database=" + databases[0], server + ";Database=" + databases[1]);
        }
        finally
        {
            foreach (var database in databases)
            {
                command.CommandText = $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]";
                command.ExecuteNonQuery();
            }
        }
    }

    private static async Task RoundTrip(string? upgradeDatabase = null, string? freshDatabase = null)
    {
        var ct = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("apphost-content-reinstall-");
        try
        {
            var export = Path.Combine(temp.FullName, "project-export");
            var current = Path.Combine(temp.FullName, "upgraded");
            var fresh = Path.Combine(temp.FullName, "fresh");
            var host = ReinstallFiles.Compose(null, Path.Combine(temp.FullName, "unused"), []);
            var typeTemplate = host.Files.Single(f => f.Path == "ContentTypes/reportpage.config").Xml;
            var stableType = WriteType(export, typeTemplate, "retainedPage");
            var oldType = WriteType(export, typeTemplate, "retiredPage");
            var pageTemplate = host.Files.Single(f => f.Path == "Content/data-sources.config").Xml;
            var parentKey = Guid.NewGuid();
            Directory.CreateDirectory(Path.Combine(export, "Content"));
            var parentFile = Path.Combine(export, "Content", "former-parent.config");
            RootPage(pageTemplate, parentKey, "Former parent", "retainedPage").Save(parentFile);
            var survivingParentKey = Guid.NewGuid();
            RootPage(pageTemplate, survivingParentKey, "Permanent parent", "retainedPage")
                .Save(Path.Combine(export, "Content", "permanent-parent.config"));
            TestSiteOptions Options(string root)
            {
                var options = new TestSiteOptions {
                    Application = typeof(Program).Assembly, Root = root,
                    Settings = { [USyncFiles.HostExportSetting] = export },
                };
                if ((root == fresh ? freshDatabase : upgradeDatabase) is { } connection)
                {
                    options.Settings["ConnectionStrings:umbracoDbDSN"] = connection;
                    options.Settings["ConnectionStrings:umbracoDbDSN_ProviderName"] = "Microsoft.Data.SqlClient";
                }
                return options;
            }
            const string previousTitle = "Title from previous revision";
            const string auditMarker = "Audit entry before reinstall";
            const string group = "Site readers";
            Guid orphan, child, rejected, retained;
            byte[] rejectedExport;
            string rejectedPath;
            await using (var first = await TestSite.StartAsync(Options(current), ct))
            {
                using var scope = first.CreateScope();
                var services = scope.ServiceProvider;
                var contents = services.GetRequiredService<IContentService>();
                IContent Create(string name, string alias, int parentId = Constants.System.Root)
                {
                    var page = contents.Create(name, parentId, alias);
                    Assert.True(contents.Save(page).Success);
                    Assert.True(contents.Publish(page, ["*"]).Success);
                    return page;
                }
                var top = Create("Orphan subtree", "retainedPage", contents.GetById(parentKey)!.Id);
                orphan = top.Key;
                child = Create("Orphan child", "retainedPage", top.Id).Key;
                rejected = Create("Page with old type", "retiredPage").Key;
                var page = Create(previousTitle, "retainedPage", contents.GetById(survivingParentKey)!.Id);
                retained = page.Key;
                page.Name = "Current retained page";
                Assert.True(contents.Save(page).Success);
                Assert.True(contents.Publish(page, ["*"]).Success);
                Assert.Contains(contents.GetVersions(page.Id), version => version.Name == previousTitle);
                var login = Create("Log in", "retainedPage");
                first.CreateMember("reader", "reader@example.invalid", "Reader", group);
                first.CreateMember("outsider", "outsider@example.invalid", "Outside reader group");
                var access = new PublicAccessEntry(page, login, login, []);
                access.AddRule(group, Constants.Conventions.PublicAccess.MemberRoleRuleType);
                Assert.True(services.GetRequiredService<IPublicAccessService>().Save(access).Success);
                var audit = services.GetRequiredService<IAuditService>();
                await audit.AddAsync(AuditType.Custom, Constants.Security.SuperUserKey, page.Id, "Document", auditMarker, null);
                Assert.Contains((await audit.GetItemsByEntityAsync(page.Id, 0, 100)).Items, item => item.Comment == auditMarker);
                var redirects = services.GetRequiredService<IRedirectUrlService>();
                redirects.RegisterWithStatus("/previous-url", retained, null);
                Assert.NotNull(await redirects.GetMostRecentRedirectUrlAsync("/previous-url", null));
                var notifications = services.GetRequiredService<INotificationService>();
                var user = (await services.GetRequiredService<IUserService>().GetAsync(Constants.Security.SuperUserKey))!;
                notifications.SetNotifications(user, page, ["U"]);
                Assert.NotEmpty(notifications.GetEntityNotifications(page) ?? []);
                var handlers = services.GetRequiredService<ISyncHandlerFactory>()
                    .GetValidHandlers(new SyncHandlerOptions { Action = HandlerActions.Export });
                var actions = await services.GetRequiredService<ISyncService>().ExportAsync(first.USyncFolder, handlers, null);
                Assert.All(actions, action => Assert.True(action.Success, action.Message));
                var original = Directory.EnumerateFiles(Path.Combine(first.USyncFolder, "Content"), "*.config", SearchOption.AllDirectories)
                    .Single(f => (Guid?)XElement.Load(f).Attribute("Key") == rejected);
                rejectedPath = Path.GetRelativePath(first.USyncFolder, original);
                rejectedExport = await File.ReadAllBytesAsync(original, ct);
            }

            File.Delete(oldType);
            File.Delete(parentFile);
            var shared = host.Files.Single(f => f.Path == "ContentTypes/reportpage.config");
            var projectType = new XElement(shared.Xml);
            var properties = projectType.Element("GenericProperties")!;
            var extra = new XElement(properties.Elements().First());
            extra.SetElementValue("Key", Guid.NewGuid());
            extra.SetElementValue("Alias", "projectReleaseProperty");
            extra.SetElementValue("Name", "Project release property");
            properties.Add(extra);
            projectType.Save(Path.Combine(export, shared.Path));
            var newPageKey = Guid.NewGuid();
            var applicationPage = RootPage(pageTemplate, newPageKey, "New project report", "reportPage");
            applicationPage.Element("Properties")!.Add(
                new XElement("reportName", new XElement("Value", "fixture-report")),
                new XElement("projectReleaseProperty", new XElement("Value", "Release-specific report")));
            applicationPage.Save(Path.Combine(export, "Content", "project-report.config"));

            string[] upgradedProperties;
            await using (var after = await TestSite.StartAsync(Options(current), ct))
            {
                using var scope = after.CreateScope();
                var services = scope.ServiceProvider;
                var contents = services.GetRequiredService<IContentService>();
                var types = services.GetRequiredService<IContentTypeService>();
                Assert.Null(contents.GetById(parentKey));
                Assert.Null(types.Get("retiredPage"));
                Assert.True(contents.GetById(orphan)!.Trashed);
                Assert.True(contents.GetById(child)!.Trashed);
                Assert.Null(contents.GetById(rejected));
                var page = contents.GetById(retained)!;
                Assert.Equal("Current retained page", page.Name);
                Assert.True(page.Published);
                Assert.Equal(contents.GetById(survivingParentKey)!.Id, page.ParentId);
                Assert.Equal("Release-specific report", contents.GetById(newPageKey)!.GetValue<string>("projectReleaseProperty"));
                Assert.DoesNotContain(contents.GetVersions(page.Id), version => version.Name == previousTitle);
                var audit = services.GetRequiredService<IAuditService>();
                Assert.DoesNotContain((await audit.GetItemsByEntityAsync(page.Id, 0, 100)).Items, item => item.Comment == auditMarker);
                Assert.Null(await services.GetRequiredService<IRedirectUrlService>().GetMostRecentRedirectUrlAsync("/previous-url", null));
                Assert.Empty(services.GetRequiredService<INotificationService>().GetEntityNotifications(page) ?? []);
                var publicAccess = services.GetRequiredService<IPublicAccessService>();
                var access = await publicAccess.GetEntryByContentKeyWithoutAncestorsAsync(page.Key);
                Assert.Equal(group, Assert.Single(access.Result!.Rules).RuleValue);
                var members = services.GetRequiredService<IMemberService>();
                Assert.True(publicAccess.HasAccess(page.Id, contents, "reader", members.GetAllRoles("reader")));
                Assert.False(publicAccess.HasAccess(page.Id, contents, "outsider", members.GetAllRoles("outsider")));
                var aside = Path.Combine(after.InstanceRoot, "uSync-set-aside", rejectedPath);
                Assert.Equal(rejectedExport, await File.ReadAllBytesAsync(aside, ct));
                Assert.False(File.Exists(Path.Combine(after.USyncFolder, rejectedPath)));
                var journal = Assert.Single(Directory.GetDirectories(Path.Combine(after.InstanceRoot, ".apphost", "upgrade")));
                Assert.True(File.Exists(Path.Combine(journal, "completed.json")));
                var report = JsonSerializer.Deserialize<ReinstallFiles.CleanupReport>(await File.ReadAllTextAsync(Path.Combine(journal, "content-restore.json"), ct))!;
                Assert.Contains(orphan, report.Recycled);
                Assert.Contains(aside, report.SetAside.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
                upgradedProperties = SharedProperties(types);
                Assert.Contains("projectReleaseProperty", upgradedProperties);
            }
            await using var clean = await TestSite.StartAsync(Options(fresh), ct);
            using var cleanScope = clean.CreateScope();
            var freshTypes = cleanScope.ServiceProvider.GetRequiredService<IContentTypeService>();
            Assert.Equal(upgradedProperties, SharedProperties(freshTypes));
            Assert.Equal((Guid)XElement.Load(stableType).Attribute("Key")!, freshTypes.Get("retainedPage")!.Key);
            Assert.Null(freshTypes.Get("retiredPage"));
            var freshContent = cleanScope.ServiceProvider.GetRequiredService<IContentService>();
            Assert.Null(freshContent.GetById(parentKey));
            Assert.Equal("Release-specific report", freshContent.GetById(newPageKey)!.GetValue<string>("projectReleaseProperty"));
        }
        finally { DeleteTestSite(temp); }
    }

    private static void DeleteTestSite(DirectoryInfo folder)
    {
        SqliteConnection.ClearAllPools();
        try { folder.Delete(true); }
        catch (IOException) { } // The test host's log sink can briefly hold an open file.
    }

    private static string[] SharedProperties(IContentTypeService types) =>
        types.Get("reportPage")!.PropertyTypes.Select(p => p.Alias).Order(StringComparer.Ordinal).ToArray();

    private static XElement RootPage(XElement template, Guid key, string name, string type)
    {
        var page = new XElement(template);
        page.SetAttributeValue("Key", key);
        page.SetAttributeValue("Alias", name);
        var info = page.Element("Info")!;
        info.SetElementValue("Path", "/" + name.Replace(" ", ""));
        info.SetElementValue("ContentType", type);
        info.Element("NodeName")!.SetAttributeValue("Default", name);
        return page;
    }

    private static string WriteType(string export, XElement template, string alias)
    {
        var type = new XElement(template);
        type.SetAttributeValue("Key", Guid.NewGuid());
        type.SetAttributeValue("Alias", alias);
        type.SetAttributeValue("Level", 1);
        var info = type.Element("Info")!;
        info.SetElementValue("Name", alias);
        info.Element("Folder")!.Remove();
        info.Element("AllowedTemplates")!.RemoveNodes();
        info.SetElementValue("DefaultTemplate", "");
        type.Element("GenericProperties")!.RemoveNodes();
        type.Element("Tabs")!.RemoveNodes();
        var folder = Directory.CreateDirectory(Path.Combine(export, "ContentTypes"));
        var file = Path.Combine(folder.FullName, alias + ".config");
        type.Save(file);
        return file;
    }
}
