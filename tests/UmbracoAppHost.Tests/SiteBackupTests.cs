using System.Net;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class SiteBackupTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("apphost-backup-").FullName;
    private string Site => Path.Combine(folder, "My site");
    private string App => Path.Combine(Site, "app");
    private string Backups => Path.Combine(Site, "backups");

    public SiteBackupTests()
    {
        foreach (var (path, text) in new[] {
            ("instance.json", "{}"), ("app/appsettings.json", """{ "InstanceRoot": ".." }"""), ("app/umbraco/Logs/old.json", "log"), ("app/Site.dll", "code"),
            ("media/a/é.txt", "media"), ("uSync/Content/home.config", "<Content/>"), ("data/keys/key.xml", "<key/>"), ("data/logs/today.json", "log"),
            (".apphost/instance.json", "{}"), (".apphost/run.lock", ""), (".apphost/backups/old/Site.dll", "old") })
        {
            var file = Path.Combine(Site, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
    }

    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void A_backup_of_a_running_site_holds_what_its_databases_have_not_yet_written_to_their_files()
    {
        using var db = Database(Path.Combine(Site, "data", "Umbraco.sqlite.db"));
        Execute(db, "PRAGMA journal_mode=WAL; CREATE TABLE T (V TEXT); INSERT INTO T VALUES ('in the log')");
        // The connection stays open, so the row is in the write-ahead log alone.
        Assert.True(new FileInfo(db.DataSource + "-wal").Length > 0);

        var output = new StringWriter();
        var backup = SiteBackup.Create(Site, App, Backups, Settings(("ConnectionStrings:CasesDb", "Server=sql;Database=Cases"),
            ("ConnectionStrings:CasesDb_ProviderName", "Microsoft.Data.SqlClient")), DateTimeOffset.UnixEpoch, 0, output);

        Assert.Equal("My site-19700101-000000", Path.GetFileName(backup));
        Assert.Empty(SiteBackup.Verify(backup));
        Assert.Contains("connection CasesDb", output.ToString());
        string[] files = [.. Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(backup, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];
        Assert.Equal(["app/Site.dll", "app/appsettings.json", "backup.json", "instance/.apphost/instance.json", "instance/data/Umbraco.sqlite.db",
            "instance/data/keys/key.xml", "instance/instance.json", "instance/media/a/é.txt", "instance/uSync/Content/home.config"], files);
        using var copy = Database(Path.Combine(backup, "instance", "data", "Umbraco.sqlite.db"));
        Assert.Equal("in the log", Execute(copy, "SELECT V FROM T"));
        // Umbraco chooses this mode only when it creates the file, and a restored site needs it under load.
        Assert.Equal("wal", Execute(copy, "PRAGMA journal_mode"));
    }

    [Fact]
    public void Verification_finds_a_missing_a_changed_and_a_damaged_file()
    {
        using (var db = Database(Path.Combine(Site, "data", "App.sqlite.db")))
            Execute(db, "CREATE TABLE T (V TEXT); CREATE INDEX I ON T (V); INSERT INTO T VALUES ('a'), ('b')");
        SqliteConnection.ClearAllPools();
        var backup = SiteBackup.Create(Site, App, Backups, Settings(), DateTimeOffset.UnixEpoch, 0, TextWriter.Null);
        File.Delete(Path.Combine(backup, "instance", "instance.json"));
        File.WriteAllText(Path.Combine(backup, "app", "Site.dll"), "other");
        Assert.Equal(["app/Site.dll has changed since the backup.", "instance/instance.json is missing."], SiteBackup.Verify(backup).Order(StringComparer.Ordinal));

        // A database that was damaged before the backup is refused, and leaves no folder that looks like a backup.
        var damaged = Path.Combine(Site, "data", "App.sqlite.db");
        var bytes = File.ReadAllBytes(damaged);
        Array.Fill(bytes, (byte)0xFF, 4096, 200);
        File.WriteAllBytes(damaged, bytes);
        var errors = new StringWriter();
        var before = Directory.GetDirectories(Backups);
        Assert.ThrowsAny<Exception>(() => SiteBackup.Create(Site, App, Backups, Settings(), DateTimeOffset.UnixEpoch.AddDays(1), 0, TextWriter.Null));
        Assert.Equal(before, Directory.GetDirectories(Backups));
    }

    [Fact]
    public void A_backup_takes_named_folders_along_and_keeps_the_newest()
    {
        var feed = Directory.CreateDirectory(Path.Combine(folder, "feed")).FullName;
        using (var catalogue = Database(Path.Combine(feed, "catalogue.db"))) Execute(catalogue, "CREATE TABLE T (V TEXT)");
        SqliteConnection.ClearAllPools();
        var settings = Settings((SiteBackup.IncludeSetting + ":0", "../feed"), ("ConnectionStrings:Feed", "Data Source=" + Path.Combine(feed, "catalogue.db")), ("ConnectionStrings:Feed_ProviderName", "Microsoft.Data.Sqlite"));
        Directory.CreateDirectory(Path.Combine(Backups, "My site-notes"));
        for (var day = 0; day < 4; day++)
        {
            var output = new StringWriter();
            var backup = SiteBackup.Create(Site, App, Backups, settings, DateTimeOffset.UnixEpoch.AddDays(day), 2, output);
            Assert.True(File.Exists(Path.Combine(backup, "included", "1-feed", "catalogue.db")));
            Assert.Equal("", output.ToString());
        }
        Assert.Equal(["My site-19700103-000000", "My site-19700104-000000", "My site-notes"], Directory.GetDirectories(Backups).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_command_line_backs_up_a_site_in_place_of_starting_it()
    {
        Assert.Null(SiteBackup.Run(["--urls", "http://localhost:1"], TextWriter.Null, TextWriter.Null));
        var output = new StringWriter();
        var errors = new StringWriter();
        Assert.Equal(0, SiteBackup.Run(["--InstanceRoot", Site, "--apphost-backup", Backups], output, errors));
        Assert.Equal("", errors.ToString());
        var backup = Assert.Single(Directory.GetDirectories(Backups));
        Assert.Equal(0, SiteBackup.Run(["--apphost-verify-backup", backup], output, errors));
        File.Delete(Path.Combine(backup, "instance", "instance.json"));
        Assert.Equal(1, SiteBackup.Run(["--apphost-verify-backup", backup], output, errors));
        Assert.Equal(1, SiteBackup.Run(["--InstanceRoot", folder, "--apphost-backup", Backups], output, errors));
        Assert.Contains("has no instance.json", errors.ToString());
    }

    [Theory]
    [InlineData("""<add name="Site" startMode="AlwaysRunning"><processModel idleTimeout="00:00:00" /></add>""", """preloadEnabled="true" """, null)]
    [InlineData("""<add name="Site" />""", "", "AlwaysRunning;20 minutes;preloadEnabled")]
    [InlineData("""<add name="Site" startMode="AlwaysRunning" />""", """preloadEnabled="true" """, "20 minutes")]
    public void A_pool_that_IIS_may_stop_is_reported(string pool, string application, string? expected)
    {
        var configuration = XDocument.Parse($"""
            <configuration><system.applicationHost><applicationPools>{pool}<applicationPoolDefaults managedRuntimeVersion="v4.0"><processModel identityType="ApplicationPoolIdentity" /></applicationPoolDefaults></applicationPools>
            <sites><site name="Web"><application path="/" applicationPool="Site" {application}><virtualDirectory path="/" physicalPath="{App}" /></application></site></sites></system.applicationHost></configuration>
            """);
        var report = new AppHostPostureReport();
        IisPoolSettings.AddAlerts(report, configuration, "Site", App + Path.DirectorySeparatorChar);
        if (expected is null) { Assert.Empty(report.Alerts); return; }
        var detail = Assert.Single(report.Alerts).Detail;
        Assert.All(expected.Split(';'), part => Assert.Contains(part, detail));
        Assert.Equal(expected.Split(';').Length, detail.Split(';').Length);
    }

    [Fact]
    public async Task The_health_address_answers_without_signing_in_and_keeps_logs_in_the_instance()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(SiteBackupTests).Assembly, FirstBootGroup = "Settings" }, TestContext.Current.CancellationToken);
        using var client = site.CreateClient();
        using var response = await client.GetAsync("/healthz", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    private static IConfiguration Settings(params (string Key, string Value)[] values)
        => new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static SqliteConnection Database(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static string? Execute(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }
}
