using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using ContentType = Umbraco.Cms.Core.Models.ContentType;
using Umbraco.Cms.Core.Strings;
using uSync.BackOffice.SyncHandlers.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Services;
using uSync.BackOffice;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Tests;

/// <summary>A site across builds: each start brings it the definitions of the build it runs, once, before the application installs its content.</summary>
[Collection("Umbraco hosts")]
[OwnInstall]
public sealed class SiteDefinitionsTests
{
    /// <summary>What the starts of one site did: each import uSync began, and the release note the site held when its definitions were ready.</summary>
    private sealed class StartLog
    {
        public int Imports { get; set; }
        public List<string?> Ready { get; } = [];
        public bool ProbeGate { get; set; }
        public bool FailExport { get; set; }
        public bool FailConversion { get; set; }
        public string? FailWith { get; set; }
    }

    private sealed class Participant(StartLog log) : IAppHostUpgradeParticipant
    {
        public Task ExportAsync(string journalDirectory, CancellationToken ct)
        {
            if (log.FailExport) throw new IOException("Fixture interrupted during export.");
            File.WriteAllText(Path.Combine(journalDirectory, "application.txt"), "Application snapshot");
            return Task.CompletedTask;
        }

        public Task ConvertMemberKeysAsync(IReadOnlyDictionary<int, Guid> keys, CancellationToken ct) =>
            log.FailConversion ? throw new IOException("Fixture interrupted before the drop.") : Task.CompletedTask;

        public Task RestoreAsync(string journalDirectory, CancellationToken ct)
        {
            Assert.Equal("Application snapshot", File.ReadAllText(Path.Combine(journalDirectory, "application.txt")));
            return Task.CompletedTask;
        }
    }

    /// <summary>Stands in for an application: it reads a dictionary item of the host's export when the definitions are ready, as an installer would use them.</summary>
    private sealed class Application(StartLog log, IDictionaryItemService dictionary, IServer server)
        : INotificationAsyncHandler<uSyncImportStartingNotification>, INotificationAsyncHandler<DefinitionsReadyNotification>
    {
        public Task HandleAsync(uSyncImportStartingNotification notification, CancellationToken cancellationToken)
        {
            log.Imports++;
            return Task.CompletedTask;
        }

        public async Task HandleAsync(DefinitionsReadyNotification notification, CancellationToken cancellationToken)
        {
            log.Ready.Add((await dictionary.GetAsync("release-note"))?.Translations.FirstOrDefault(translation => translation.LanguageIsoCode == "en")?.Value);
            if (log.ProbeGate)
            {
                var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(address) };
                foreach (var path in new[] { "/", "/umbraco", "/umbraco/management/api/v1/security/back-office/authorize", "/media/test.txt" })
                {
                    using var response = await client.GetAsync(path, cancellationToken);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore);
                }
            }
            if (log.FailWith is { } message) throw new InvalidOperationException(message);
        }
    }

    [Fact]
    public async Task A_new_site_whose_application_cannot_install_its_content_does_not_come_up()
    {
        // A new site finishes installing after the web server has started, so the failure reaches the start that waits for it.
        var log = new StartLog { FailWith = "The application's first installation failed." };
        var error = await Assert.ThrowsAnyAsync<Exception>(() => TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            UseInstallSnapshot = false,
            FirstBootGroup = "All",
            InstallTimeout = TimeSpan.FromSeconds(90),
            ConfigureBuilder = builder =>
            {
                builder.Services.AddSingleton(log);
                builder.Services.AddTransient<INotificationAsyncHandler<DefinitionsReadyNotification>, Application>();
            },
        }, TestContext.Current.CancellationToken));
        Assert.Single(log.Ready);
        Assert.Contains("The application's first installation failed.", error.ToString());
    }

    [Fact]
    public async Task Report_only_requires_an_installed_site_and_never_resumes_an_open_journal()
    {
        var root = Directory.CreateTempSubdirectory("apphost-report-only-");
        try
        {
            var options = new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = root.FullName,
                Settings = { ["UmbracoAppHost:Upgrade:ReportOnly"] = "true" },
            };
            var ct = TestContext.Current.CancellationToken;
            var state = Path.Combine(root.FullName, "instance", ".apphost");
            var working = Path.Combine(root.FullName, "instance", "uSync");
            var blank = await Assert.ThrowsAsync<StartupFailure>(() => TestSite.StartAsync(options, ct));
            Assert.Contains("no installed CMS", blank.Message);
            var report = Path.Combine(state, "upgrade", "inspection.json");
            Assert.Contains("no installed CMS", await File.ReadAllTextAsync(report, ct));
            Assert.False(Directory.Exists(working));
            Assert.False(File.Exists(Path.Combine(root.FullName, "umbraco.db")));
            var active = Path.Combine(state, "upgrade", "active.json");
            const string original = """{"Id":"interrupted-journal"}""";
            await File.WriteAllTextAsync(active, original, ct);
            var blocked = await Assert.ThrowsAsync<StartupFailure>(() => TestSite.StartAsync(options, ct));
            Assert.Contains("Turn off UmbracoAppHost:Upgrade:ReportOnly", blocked.Message);
            Assert.Equal(original, await File.ReadAllTextAsync(active, ct));
            Assert.False(Directory.Exists(working));
            Assert.False(File.Exists(Path.Combine(root.FullName, "umbraco.db")));

            // Ordinary installation still checks the site's ability to create and export uSync files.
            File.Delete(active);
            options.Settings["UmbracoAppHost:Upgrade:ReportOnly"] = "false";
            await File.WriteAllTextAsync(working, "A file blocks the required directory.", ct);
            var storage = await Assert.ThrowsAsync<StartupFailure>(() => TestSite.StartAsync(options, ct));
            Assert.Contains(storage.Problems, problem => problem.Description.Contains("uSync folder"));
        }
        finally { try { root.Delete(recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Inspection_names_missing_page_and_media_before_a_release_can_change_the_site()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("apphost-inspect-");
        try
        {
            var export = Directory.CreateDirectory(Path.Combine(root.FullName, "host-export", "Dictionary"));
            var release = Path.Combine(export.FullName, "fixture.config");
            void Ship(string text) => new XElement("Dictionary", new XAttribute("Key", "dca883b9-bc9d-4ee5-8144-bd1747882523"),
                new XAttribute("Alias", "inspect-release"), new XAttribute("Level", "0"), new XElement("Info"),
                new XElement("Translations", new XElement("Translation", new XAttribute("Language", "en"), text))).Save(release);
            Task<TestSite> Start(bool inspect, bool exportOnSave = false) => TestSite.StartAsync(new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = root.FullName,
                Settings = { [USyncFiles.HostExportSetting] = export.Parent!.FullName,
                    ["UmbracoAppHost:Upgrade:ReportOnly"] = inspect.ToString(), ["uSync:Settings:ExportOnSave"] = exportOnSave ? "All" : "None" },
            }, ct);

            Ship("Original");
            Guid pageKey, mediaKey;
            await using (var original = await Start(false))
            {
                using var scope = original.CreateScope();
                var services = scope.ServiceProvider;
                var type = new ContentType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root) {
                    Name = "Inspection fixture", Alias = "inspectFixture", AllowedAsRoot = true };
                Assert.True((await services.GetRequiredService<IContentTypeService>().CreateAsync(type, Constants.Security.SuperUserKey)).Success);
                var content = services.GetRequiredService<IContentService>();
                var page = content.Create("Local draft", Constants.System.Root, type.Alias);
                Assert.True(content.Save(page).Success);
                var media = services.GetRequiredService<IMediaService>();
                var folder = media.CreateMedia("Local media folder", Constants.System.Root, Constants.Conventions.MediaTypes.Folder);
                Assert.True(media.Save(folder).Success);
                pageKey = page.Key;
                mediaKey = folder.Key;
            }
            Ship("Incoming");
            var working = Path.Combine(root.FullName, "instance", "uSync");
            var marker = Path.Combine(working, "usync.config");
            File.Delete(marker);
            var previousExport = Path.Combine(working, "Dictionary", "fixture.config");
            var originalBytes = await File.ReadAllBytesAsync(previousExport, ct);
            await using (var inspection = await Start(true))
            {
                var report = Path.Combine(inspection.InstanceRoot, ".apphost", "upgrade", "inspection.json");
                using var json = JsonDocument.Parse(File.ReadAllBytes(report));
                var problems = json.RootElement.GetProperty("Problems").EnumerateArray().Select(problem => problem.GetString()!).ToArray();
                Assert.Contains(problems, problem => problem.Contains(pageKey.ToString()));
                Assert.Contains(problems, problem => problem.Contains(mediaKey.ToString()));
                Assert.Equal(originalBytes, await File.ReadAllBytesAsync(previousExport, ct));
                Assert.False(File.Exists(marker));
            }
            var previousFolder = Path.Combine(root.FullName, "saved-working-folder");
            Directory.Move(working, previousFolder);
            try
            {
                var refusal = await Assert.ThrowsAsync<StartupFailure>(() => Start(false));
                Assert.Contains(pageKey.ToString(), refusal.Message);
                Assert.False(Directory.Exists(working));
            }
            finally { if (!Directory.Exists(working)) Directory.Move(previousFolder, working); }
            Assert.False(File.Exists(Path.Combine(root.FullName, "instance", ".apphost", "upgrade", "active.json")));

            Ship("Original");
            await using (var original = await Start(false, exportOnSave: true))
            {
                using var scope = original.CreateScope();
                var services = scope.ServiceProvider;
                var content = services.GetRequiredService<IContentService>();
                var page = content.GetById(pageKey)!;
                page.Name = "Saved on ordinary restart";
                Assert.True(content.Save(page).Success);
                Assert.Contains(Directory.EnumerateFiles(Path.Combine(working, "Content"), "*.config", SearchOption.AllDirectories),
                    file => XElement.Load(file) is { Name.LocalName: "Content" } xml && (Guid?)xml.Attribute("Key") == pageKey);
                Assert.NotNull(services.GetRequiredService<IMediaService>().GetById(mediaKey));
                var handlers = services.GetRequiredService<ISyncHandlerFactory>().GetValidHandlers(new SyncHandlerOptions { Action = HandlerActions.Export });
                var result = await services.GetRequiredService<ISyncService>().ExportAsync(original.USyncFolder, handlers, null);
                Assert.All(result, action => Assert.True(action.Success, action.Message));
            }
            Ship("Incoming");
            await using var checkedSite = await Start(true);
            using var checkedReport = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(checkedSite.InstanceRoot, ".apphost", "upgrade", "inspection.json")));
            Assert.Empty(checkedReport.RootElement.GetProperty("Problems").EnumerateArray());
        }
        finally { try { root.Delete(recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task A_site_takes_each_builds_definitions_once_and_before_the_application_installs_its_content()
    {
        var root = Directory.CreateTempSubdirectory("apphost-definitions-").FullName;
        // The host's own export, as a host project's uSync folder is: one dictionary item a release changes.
        var export = Path.Combine(root, "host-export");
        Directory.CreateDirectory(Path.Combine(export, "Dictionary"));
        void Ship(string note) => File.WriteAllText(Path.Combine(export, "Dictionary", "release-note.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <Dictionary Key="6f0f1a52-5a5e-4c1b-9a3e-0d1f7b0c2a11" Alias="release-note" Level="0">
              <Info />
              <Translations>
                <Translation Language="en">{note}</Translation>
              </Translations>
            </Dictionary>
            """);
        var log = new StartLog();
        Task<TestSite> StartAsync() => TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            Root = root,
            FirstBootGroup = "All",
            Settings = { [USyncFiles.HostExportSetting] = export, ["ConnectionStrings:umbracoDbDSN"] = "" },
            ConfigureBuilder = builder =>
            {
                builder.Services.AddSingleton(log);
                builder.Services.AddAppHostUpgradeParticipant<Participant>();
                builder.Services.AddTransient<INotificationAsyncHandler<uSyncImportStartingNotification>, Application>();
                builder.Services.AddTransient<INotificationAsyncHandler<DefinitionsReadyNotification>, Application>();
            },
        }, TestContext.Current.CancellationToken);
        var state = Path.Combine(root, "instance", ".apphost");
        var manifest = Path.Combine(state, "installed-release.json");
        var active = Path.Combine(state, "upgrade", "active.json");
        var database = Path.Combine(root, "instance", "data", "Umbraco.sqlite.db");
        object? Sql(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }
        try
        {
            Ship("First release");
            await using (var site = await StartAsync())
            {
                Assert.Equal("First release", log.Ready[^1]);
                Assert.True(File.Exists(manifest));
            }
            var first = File.ReadAllText(manifest);
            await using (var same = await StartAsync())
            {
                Assert.Equal(1, log.Imports);
                Assert.Equal(first, File.ReadAllText(manifest));
            }

            // A missing disposable log table is harmless; unrelated application records and EF history are not.
            Sql("DROP TABLE umbracoLogViewerQuery");
            Sql("CREATE TABLE applicationCases(caseId INTEGER PRIMARY KEY, title TEXT)");
            Sql("INSERT INTO applicationCases VALUES(7,'Case from release one')");
            Sql("INSERT INTO __EFMigrationsHistory(MigrationId,ProductVersion) VALUES('application-transition','1')");
            Ship("Second release");
            log.FailExport = true;
            Assert.Contains("during export", (await Assert.ThrowsAsync<IOException>(StartAsync)).Message);
            Assert.False(File.Exists(active));
            log.FailExport = false;
            log.FailConversion = true;
            Assert.Contains("before the drop", (await Assert.ThrowsAsync<IOException>(StartAsync)).Message);
            Assert.True(File.Exists(active));
            Assert.Equal("Case from release one", Sql("SELECT title FROM applicationCases WHERE caseId=7"));
            Assert.Contains("First release", File.ReadAllText(Path.Combine(root, "instance", "uSync", "Dictionary", "release-note.config")));
            log.FailConversion = false;
            log.ProbeGate = true;
            log.FailWith = "Fail after uSync and before reopening the site.";
            var error = await Assert.ThrowsAnyAsync<Exception>(StartAsync);
            Assert.Contains(log.FailWith, error.ToString());
            Assert.True(File.Exists(active));
            Assert.Equal(first, File.ReadAllText(manifest));
            log.FailWith = null;
            await using (var restored = await StartAsync())
            {
                Assert.Equal("Second release", log.Ready[^1]);
                Assert.False(File.Exists(active));
                Assert.Equal("Case from release one", Sql("SELECT title FROM applicationCases WHERE caseId=7"));
                Assert.Equal(1L, Sql("SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId='application-transition'"));
                Assert.NotEqual(first, File.ReadAllText(manifest));
                Assert.Single(Directory.GetFiles(Path.Combine(state, "upgrade"), "completed.json", SearchOption.AllDirectories));
            }
            Assert.Single(Directory.GetFiles(Path.Combine(state, "upgrade"), "Umbraco.sqlite.db", SearchOption.AllDirectories));
            log.ProbeGate = false;
            var imports = log.Imports;
            await using (var same = await StartAsync()) Assert.Equal(imports, log.Imports);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
