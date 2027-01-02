using Umbraco.Cms.Core.Models.ContentEditing;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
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

namespace UmbracoAppHost.Reinstall.Tests;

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
            var host = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, Path.Combine(temp.FullName, "unused"), []);
            var bad = RootPage(host.Files.Single(f => f.Path == "Content/data-sources.config").Xml,
                Guid.NewGuid(), "Item with missing type", "unavailableDocType");
            bad.Save(Path.Combine(project, "Content", "bad-item.config"));
            var error = await Assert.ThrowsAnyAsync<Exception>(() => TestSite.StartAsync(new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = temp.FullName,
                Settings = { [USyncFiles.HostExportSetting] = project },
            }, TestContext.Current.CancellationToken));
            Assert.Contains("uSync could not restore the site", error.ToString());
            Assert.Contains("bad-item.config", error.ToString());
            using var db = new SqliteConnection($"Data Source={Path.Combine(temp.FullName, "umbraco.db")};Pooling=False");
            await db.OpenAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("appHostInstallation", await ReinstallDatabase.TableNamesAsync(db, TestContext.Current.CancellationToken));
        }
        finally { DeleteTestSite(temp); }
    }

    [Fact]
    public async Task A_missing_access_page_keeps_recovery_pending_until_protection_is_restored()
    {
        var ct = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("apphost-access-reinstall-");
        try
        {
            var export = Path.Combine(temp.FullName, "project");
            var folder = Directory.CreateDirectory(Path.Combine(export, "Content"));
            var host = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, Path.Combine(temp.FullName, "unused"), []);
            var template = host.Files.Single(f => f.Path == "Content/data-sources.config").Xml;
            WriteType(export, host.Files.Single(f => f.Path == "ContentTypes/reportpage.config").Xml, "accessPage");
            var login = Guid.NewGuid();
            var denied = Guid.NewGuid();
            var loginFile = Path.Combine(folder.FullName, "login.config");
            var deniedFile = Path.Combine(folder.FullName, "denied.config");
            void ShipLogin() => RootPage(template, login, "Login", "accessPage").Save(loginFile);
            void ShipDenied() => RootPage(template, denied, "Denied", "accessPage").Save(deniedFile);
            ShipLogin();
            ShipDenied();
            var protection = new EphemeralDataProtectionProvider();
            var options = new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = temp.FullName, UseInstallSnapshot = false,
                Settings = { [USyncFiles.HostExportSetting] = export },
                ConfigureBuilder = builder => builder.Services.AddSingleton<IDataProtectionProvider>(protection),
            };
            Guid key, endpoint;
            string group;
            await using (var first = await TestSite.StartAsync(options, ct))
            {
                using var scope = first.CreateScope();
                var services = scope.ServiceProvider;
                var contents = services.GetRequiredService<IContentService>();
                var page = contents.Create("Local private page", Constants.System.Root, "accessPage");
                Assert.True(contents.Save(page).Success);
                Assert.True(contents.Publish(page, ["*"]).Success);
                key = page.Key;
                first.CreateMember("reader", "reader@example.invalid", "Reader", "Site readers");
                var access = new PublicAccessEntry(page, contents.GetById(login)!, contents.GetById(denied)!, []);
                access.AddRule("Site readers", Constants.Conventions.PublicAccess.MemberRoleRuleType);
                Assert.True(services.GetRequiredService<IPublicAccessService>().Save(access).Success);
                group = (await services.GetRequiredService<IMemberGroupService>().GetByNameAsync("Site readers"))!.Key.ToString();
                var restricted = contents.Create("Restricted endpoint", Constants.System.Root, "apiEndpoint");
                restricted.SetValue("readGroups", group);
                Assert.True(contents.Save(restricted).Success);
                endpoint = restricted.Key;
                var handlers = services.GetRequiredService<ISyncHandlerFactory>()
                    .GetValidHandlers(new SyncHandlerOptions { Action = HandlerActions.Export });
                var actions = await services.GetRequiredService<ISyncService>().ExportAsync(first.USyncFolder, handlers, null);
                Assert.All(actions, action => Assert.True(action.Success, action.Message));
            }

            async Task VerifyStopped(Guid missing)
            {
                var error = await Assert.ThrowsAnyAsync<Exception>(() => TestSite.StartAsync(options, ct));
                Assert.Contains("Could not restore page protection", error.ToString());
                Assert.Contains(key.ToString(), error.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.Contains(missing.ToString(), error.ToString(), StringComparison.OrdinalIgnoreCase);
                using var db = new SqliteConnection($"Data Source={Path.Combine(temp.FullName, "umbraco.db")};Pooling=False");
                await db.OpenAsync(ct);
                var state = await ReinstallDatabase.ReadAsync(db, await ReinstallDatabase.TableNamesAsync(db, ct), ct);
                Assert.NotNull(state!.Accounts);
                Assert.Null(state.Release);
            }

            File.Delete(loginFile);
            await VerifyStopped(login);
            ShipLogin();
            File.Delete(deniedFile);
            await VerifyStopped(denied);
            ShipDenied();
            await using var restored = await TestSite.StartAsync(options, ct);
            using var finalScope = restored.CreateScope();
            var rules = finalScope.ServiceProvider.GetRequiredService<IPublicAccessService>();
            var result = await rules.GetEntryByContentKeyWithoutAncestorsAsync(key);
            Assert.Equal("Site readers", Assert.Single(result.Result!.Rules).RuleValue);
            var saved = finalScope.ServiceProvider.GetRequiredService<IContentService>().GetById(endpoint)!;
            Assert.Equal(group, saved.GetValue<string>("readGroups"));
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
            var host = ReinstallFiles.Compose(ReferenceFoundation.Libraries, null, Path.Combine(temp.FullName, "unused"), []);
            // Start with the pre-extraction assignments on a real site. After the first export
            // the new release supplies the same property keys with plugin-owned text controls.
            var ownedTextKeys = new HashSet<Guid> {
                Guid.Parse("f10a6149-4e8d-47f0-a5fb-9cc5d4875701"),
                Guid.Parse("d2730911-9fbd-403d-aed6-d321593bad46"),
            };
            var originalTextTypes = new List<string>();
            foreach (var file in host.Files.Where(f => f.Item.Kind == "ContentType"))
            {
                var original = new XElement(file.Xml);
                var definitions = original.Descendants("Definition").Where(e => Guid.TryParse(e.Value, out var key) && ownedTextKeys.Contains(key)).ToArray();
                if (definitions.Length == 0) continue;
                foreach (var definition in definitions) definition.Value = Constants.DataTypes.Guids.TextstringGuid.ToString();
                // The heading of a menu group had one value for every language.
                original.Descendants("GenericProperty").SingleOrDefault(property => (string?)property.Element("Alias") == "group")?.SetElementValue("Variations", "Nothing");
                var path = Path.Combine(export, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                original.Save(path);
                originalTextTypes.Add(path);
            }
            Assert.Equal(4, originalTextTypes.Count);
            var typeTemplate = host.Files.Single(f => f.Path == "ContentTypes/reportpage.config").Xml;
            var stableType = WriteType(export, typeTemplate, "retainedPage");
            var oldType = WriteType(export, typeTemplate, "retiredPage");
            var uploadType = XElement.Load(WriteType(export, typeTemplate, "uploadPage"));
            var picker = new XElement(typeTemplate.Element("GenericProperties")!.Elements().Single());
            picker.SetElementValue("Key", Guid.NewGuid());
            picker.SetElementValue("Alias", "files");
            picker.SetElementValue("Definition", Constants.DataTypes.Guids.MediaPicker3MultipleGuid);
            picker.SetElementValue("Type", Constants.PropertyEditors.Aliases.MediaPicker3);
            picker.SetElementValue("Mandatory", false);
            uploadType.Element("GenericProperties")!.Add(picker);
            var pickerTab = new XElement(typeTemplate.Element("Tabs")!.Elements().Single());
            pickerTab.SetElementValue("Key", Guid.NewGuid());
            uploadType.Element("Tabs")!.Add(pickerTab);
            uploadType.Save(Path.Combine(export, "ContentTypes", "uploadPage.config"));
            var elementTypeFile = WriteType(export, typeTemplate, "fixtureLibraryElement");
            var elementType = XElement.Load(elementTypeFile);
            var elementInfo = elementType.Element("Info")!;
            elementInfo.SetElementValue("IsElement", true);
            elementInfo.SetElementValue("AllowedInLibrary", true);
            var libraryProperty = new XElement(typeTemplate.Element("GenericProperties")!.Elements().Single());
            libraryProperty.SetElementValue("Key", Guid.NewGuid());
            libraryProperty.SetElementValue("Alias", "libraryText");
            libraryProperty.SetElementValue("Name", "Library text");
            elementType.Element("GenericProperties")!.Add(libraryProperty);
            var libraryTab = new XElement(typeTemplate.Element("Tabs")!.Elements().Single());
            libraryTab.SetElementValue("Key", Guid.NewGuid());
            elementType.Element("Tabs")!.Add(libraryTab);
            elementType.Save(elementTypeFile);
            var editedElement = Guid.NewGuid();
            var deletedElement = Guid.NewGuid();
            var changedElement = Guid.NewGuid();
            var library = Directory.CreateDirectory(Path.Combine(export, "Element"));
            void ShipElement(Guid key, string name, string value = "Original value")
            {
                var element = new XElement("Element", new XAttribute("Key", key), new XAttribute("Alias", name), new XAttribute("Level", 1),
                    new XElement("Info", new XElement("Parent", new XAttribute("Key", Guid.Empty)), new XElement("Path", "/" + name),
                        new XElement("Trashed", false), new XElement("ContentType", "fixtureLibraryElement"),
                        new XElement("CreateDate", "2026-01-01T00:00:00"), new XElement("NodeName", new XAttribute("Default", name)),
                        new XElement("SortOrder", 0), new XElement("Published", new XAttribute("Default", true)), new XElement("Schedule")),
                    new XElement("Properties", new XElement("libraryText", new XElement("Value", value))));
                element.Save(Path.Combine(library.FullName, name.ToLowerInvariant().Replace(' ', '-') + ".config"));
            }
            ShipElement(editedElement, "Edit locally");
            ShipElement(deletedElement, "Delete locally");
            ShipElement(changedElement, "Release edit");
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
                    InstallTimeout = TimeSpan.FromMinutes(upgradeDatabase is null ? 3 : 8),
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
            // PageMedia files a fresh upload on the page that uses it, and leaves alone what an editor moved out again.
            static IMedia Upload(IServiceProvider services, Guid pageKey, string name)
            {
                var (contents, media) = (services.GetRequiredService<IContentService>(), services.GetRequiredService<IMediaService>());
                var file = media.CreateMedia(name, Constants.System.Root, Constants.Conventions.MediaTypes.File);
                file.SetValue(Constants.Conventions.Media.File, "/media/" + name);
                Assert.True(media.Save(file).Success);
                var page = contents.GetById(pageKey)!;
                var earlier = page.GetValue<string>("files");
                page.SetValue("files", (string.IsNullOrEmpty(earlier) ? "[" : earlier[..^1] + ",") + $$"""{"key":"{{Guid.NewGuid()}}","mediaKey":"{{file.Key}}"}]""");
                Assert.True(contents.Save(page).Success);
                return media.GetById(file.Key)!;
            }
            static string? FolderOf(IServiceProvider services, Guid file)
            {
                var media = services.GetRequiredService<IMediaService>();
                return media.GetParent(media.GetById(file)!)?.Name;
            }
            Guid orphan, child, rejected, retained, websiteTextKey, reportTextKey, uploadPage, filed, movedOut;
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
                var stockText = (await services.GetRequiredService<IDataTypeService>().GetAsync(Constants.DataTypes.Guids.TextstringGuid))!;
                var website = contents.Create("Text fields before the split", Constants.System.Root, "appHostWebsite");
                website.SetCultureName("Text fields before the split", "en");
                website.SetValue("group", "Editorial group");
                website.SetValue("link", "/previous-link", "en");
                website.SetValue("siteTitle", "Original site title", "en");
                website.SetValue("title", "Original page title", "en");
                foreach (var alias in new[] { "group", "link", "siteTitle", "title" })
                    Assert.Equal(stockText.Id, website.Properties[alias]!.PropertyType.DataTypeId);
                Assert.True(contents.Save(website).Success);
                websiteTextKey = website.Key;
                var report = contents.Create("Report before the split", Constants.System.Root, "reportPage");
                report.SetValue("reportName", "Original report name");
                Assert.Equal(stockText.Id, report.Properties["reportName"]!.PropertyType.DataTypeId);
                Assert.True(contents.Save(report).Success);
                reportTextKey = report.Key;
                var top = Create("Orphan subtree", "retainedPage", contents.GetById(parentKey)!.Id);
                orphan = top.Key;
                child = Create("Orphan child", "retainedPage", top.Id).Key;
                var retiredPage = Create("Page with old type", "retiredPage");
                rejected = retiredPage.Key;
                var page = Create(previousTitle, "retainedPage", contents.GetById(survivingParentKey)!.Id);
                retained = page.Key;
                page.Name = "Current retained page";
                Assert.True(contents.Save(page).Success);
                Assert.True(contents.Publish(page, ["*"]).Success);
                Assert.Contains(contents.GetVersions(page.Id), version => version.Name == previousTitle);
                uploadPage = Create("Page with files", "uploadPage").Key;
                filed = Upload(services, uploadPage, "filed.pdf").Key;
                movedOut = Upload(services, uploadPage, "moved-out.pdf").Key;
                Assert.Equal("Page with files", FolderOf(services, movedOut));
                var media = services.GetRequiredService<IMediaService>();
                Assert.True(media.Move(media.GetById(movedOut)!, Constants.System.Root).Success);
                var login = Create("Log in", "retainedPage");
                first.CreateMember("reader", "reader@example.invalid", "Reader", group);
                first.CreateMember("outsider", "outsider@example.invalid", "Outside reader group");
                foreach (var protectedPage in new[] { page, retiredPage })
                {
                    var access = new PublicAccessEntry(protectedPage, login, login, []);
                    access.AddRule(group, Constants.Conventions.PublicAccess.MemberRoleRuleType);
                    Assert.True(services.GetRequiredService<IPublicAccessService>().Save(access).Success);
                }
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
                var elements = services.GetRequiredService<IElementEditingService>();
                var edit = new ElementUpdateModel { Variants = [new() { Name = "Edit locally" }],
                    Properties = [new() { Alias = "libraryText", Value = "Local edit" }] };
                Assert.True((await elements.UpdateAndPublishAsync(editedElement, edit, new HashSet<string>(), Constants.Security.SuperUserKey)).Success);
                Assert.True((await elements.DeleteAsync(deletedElement, Constants.Security.SuperUserKey)).Success);
                var handlers = services.GetRequiredService<ISyncHandlerFactory>()
                    .GetValidHandlers(new SyncHandlerOptions { Action = HandlerActions.Export });
                var actions = await services.GetRequiredService<ISyncService>().ExportAsync(first.USyncFolder, handlers, null);
                Assert.All(actions, action => Assert.True(action.Success, action.Message));
                var original = Directory.EnumerateFiles(Path.Combine(first.USyncFolder, "Content"), "*.config", SearchOption.AllDirectories)
                    .Single(f => (Guid?)XElement.Load(f).Attribute("Key") == rejected);
                rejectedPath = Path.GetRelativePath(first.USyncFolder, original);
                rejectedExport = await File.ReadAllBytesAsync(original, ct);
            }

            ShipElement(changedElement, "Release edit", "New shipped value");
            foreach (var file in originalTextTypes) File.Delete(file);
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
                var website = contents.GetById(websiteTextKey)!;
                Assert.Equal("Editorial group", website.GetValue<string>("group", "en"));
                Assert.Equal("/previous-link", website.GetValue<string>("link", "en"));
                Assert.Equal("Original site title", website.GetValue<string>("siteTitle", "en"));
                Assert.Equal("Original page title", website.GetValue<string>("title", "en"));
                var restoredReport = contents.GetById(reportTextKey)!;
                Assert.Equal("Original report name", restoredReport.GetValue<string>("reportName"));
                var dataTypes = services.GetRequiredService<IDataTypeService>();
                var pageText = (await dataTypes.GetAsync(Guid.Parse("f10a6149-4e8d-47f0-a5fb-9cc5d4875701")))!;
                foreach (var alias in new[] { "group", "link", "siteTitle", "title" })
                    Assert.Equal(pageText.Id, website.Properties[alias]!.PropertyType.DataTypeId);
                var reportText = (await dataTypes.GetAsync(Guid.Parse("d2730911-9fbd-403d-aed6-d321593bad46")))!;
                Assert.Equal(reportText.Id, restoredReport.Properties["reportName"]!.PropertyType.DataTypeId);
                Assert.Null(contents.GetById(parentKey));
                Assert.Null(types.Get("retiredPage"));
                var elements = services.GetRequiredService<IElementEditingService>();
                Assert.Equal("Local edit", (await elements.GetAsync(editedElement))!.GetValue<string>("libraryText"));
                Assert.Null(await elements.GetAsync(deletedElement));
                Assert.Equal("New shipped value", (await elements.GetAsync(changedElement))!.GetValue<string>("libraryText"));
                Assert.True(contents.GetById(orphan)!.Trashed);
                Assert.True(contents.GetById(child)!.Trashed);
                Assert.Null(contents.GetById(rejected));
                var page = contents.GetById(retained)!;
                Assert.Equal("Current retained page", page.Name);
                Assert.True(page.Published);
                Assert.Equal(contents.GetById(survivingParentKey)!.Id, page.ParentId);
                Assert.Equal("Release-specific report", contents.GetById(newPageKey)!.GetValue<string>("projectReleaseProperty"));
                Assert.DoesNotContain(contents.GetVersions(page.Id), version => version.Name == previousTitle);
                Assert.Equal("Page with files", FolderOf(services, filed));
                Assert.Null(FolderOf(services, movedOut));
                Assert.Equal("Page with files", FolderOf(services, Upload(services, uploadPage, "after-the-upgrade.pdf").Key));
                var audit = services.GetRequiredService<IAuditService>();
                Assert.DoesNotContain((await audit.GetItemsByEntityAsync(page.Id, 0, 100)).Items, item => item.Comment == auditMarker);
                Assert.Equal(retained, (await services.GetRequiredService<IRedirectUrlService>().GetMostRecentRedirectUrlAsync("/previous-url", null))?.ContentKey);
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
                await using var db = await services.GetRequiredService<ReinstallDatabase>().OpenAsync(ct);
                var record = await ReinstallDatabase.ReadAsync(db!, await ReinstallDatabase.TableNamesAsync(db!, ct), ct);
                var report = Assert.IsType<ReinstallReport>(record!.Report);
                Assert.Contains(report.SkippedAccess, item => item.Contains(rejected.ToString(), StringComparison.OrdinalIgnoreCase));
                Assert.Contains(report.Recycled, item => item.Contains(orphan.ToString()));
                Assert.Contains(Path.GetRelativePath(after.InstanceRoot, aside), report.SetAside, StringComparer.OrdinalIgnoreCase);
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

    internal static void DeleteTestSite(DirectoryInfo folder)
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

    internal static string WriteType(string export, XElement template, string alias)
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
