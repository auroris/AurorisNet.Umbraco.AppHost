using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.IIS;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Hosting;

internal sealed record AppHostSourceCommit(string Name, string? Revision, string? Commit, bool WorkingTreeChanges);
internal sealed record AppHostDeploymentInfo(
    string? Name,
    string? Build,
    string? Umbraco,
    string? Assembly,
    bool? Committed,
    IReadOnlyList<AppHostSourceCommit> Sources,
    IReadOnlyList<string> StaleDlls);

internal sealed record AppHostBackupInfo(int AppBackupCount, long AppBackupBytes, int DatabaseBackupCount, long DatabaseBackupBytes);

internal sealed record AppHostStatusSnapshot(
    string Environment,
    string? InstanceRoot,
    string ContentRoot,
    string StorageMode,
    bool RunningUnderIis,
    string? IisAppPool,
    string? IisVirtualPath,
    AppHostDeploymentInfo? Deployment,
    IReadOnlyList<string> ActivePlugins,
    IReadOnlyList<string> ActiveThemes,
    string? InstalledRelease,
    IReadOnlyList<string> LastReinstallWarnings,
    AppHostBackupInfo Backups,
    IReadOnlyList<AppHostAlert> Alerts);

/// <summary>Shared read-only inspection of core instance metadata, deployment provenance, backups and contributed posture checks.</summary>
internal static class AppHostSiteStatus
{
    internal static async Task<AppHostStatusSnapshot> CollectAsync(IServiceProvider services, CancellationToken ct)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        var web = services.GetRequiredService<IWebHostEnvironment>();
        var instance = services.GetService<AppHostInstance>();
        var server = services.GetService<IServer>();
        var iis = server?.Features.Get<IIISEnvironmentFeature>();
        var hosting = services.GetService<IOptions<HostingSettings>>()?.Value ?? new HostingSettings();
        var routing = services.GetService<IOptions<WebRoutingSettings>>()?.Value ?? new WebRoutingSettings();
        var registrations = services.GetService<AppHostPluginRegistration[]>() ?? [];
        var themes = services.GetService<SiteThemeCatalog>();

        var deployment = instance is null ? null : ReadDeploymentInfo(instance.Root, web.ContentRootPath);
        var backups = instance is null ? new AppHostBackupInfo(0, 0, 0, 0) : ReadBackupInfo(instance.Root);
        var posture = await EvaluatePostureAsync(services, configuration, web, instance, hosting, routing, deployment, backups, includeNetworkProbes: false, ct);

        string? installedRelease = null;
        var reinstallWarnings = new List<string>();
        var database = services.GetService<ReinstallDatabase>();
        if (database is not null)
        {
            try
            {
                await using var db = await database.OpenAsync(ct);
                if (db is not null)
                {
                    var installation = await ReinstallDatabase.ReadAsync(db, await ReinstallDatabase.TableNamesAsync(db, ct), ct);
                    installedRelease = installation?.Release;
                    if (installation?.Report is { } report)
                    {
                        foreach (var (name, entries) in report.Lists().Where(l => l.Entries.Length > 0))
                            reinstallWarnings.Add($"{name}: {string.Join(", ", entries)}");
                    }
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                reinstallWarnings.Add($"Could not read installation record: {error.Message}");
            }
        }

        var provider = configuration["ConnectionStrings:umbracoDbDSN_ProviderName"];
        var storageMode = instance?.ManagedSqliteFile is not null
            ? "Managed SQLite"
            : string.IsNullOrWhiteSpace(provider) ? "Unconfigured" : provider;

        var activePlugins = registrations
            .Select(r => UmbracoAppHost.Themes.ThemeLibrary.For(r.Plugin.GetType()).Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var activeThemes = themes?.Themes
            .Select(t => t.Alias)
            .OrderBy(a => a, StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        return new AppHostStatusSnapshot(
            web.EnvironmentName,
            instance?.Root,
            web.ContentRootPath,
            storageMode,
            iis is not null,
            iis?.AppPoolId,
            iis?.ApplicationVirtualPath,
            deployment,
            activePlugins,
            activeThemes,
            installedRelease,
            reinstallWarnings,
            backups,
            posture.Alerts);
    }

    internal static async Task<AppHostPostureReport> EvaluatePostureAsync(
        IServiceProvider services,
        IConfiguration configuration,
        IWebHostEnvironment web,
        AppHostInstance? instance,
        HostingSettings hosting,
        WebRoutingSettings routing,
        AppHostDeploymentInfo? deployment,
        AppHostBackupInfo backups,
        bool includeNetworkProbes,
        CancellationToken ct)
    {
        var report = new AppHostPostureReport(includeNetworkProbes);
        CollectCoreAlerts(report, configuration, web, instance, hosting, routing, deployment, backups);

        var logger = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(AppHostSiteStatus));
        foreach (var registration in services.GetServices<PostureCheckRegistration>())
        {
            try
            {
                var check = (IAppHostPostureCheck)services.GetRequiredService(registration.CheckType);
                await check.CheckAsync(report, ct);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger?.LogWarning(error, "Posture check {Check} failed", registration.CheckType.FullName);
                report.AddProbeResult("warning", registration.CheckType.Name, $"Check could not finish: {error.Message}");
            }
        }
        return report;
    }

    internal static void CollectCoreAlerts(
        AppHostPostureReport report,
        IConfiguration configuration,
        IWebHostEnvironment web,
        AppHostInstance? instance,
        HostingSettings hosting,
        WebRoutingSettings routing,
        AppHostDeploymentInfo? deployment,
        AppHostBackupInfo backups)
    {
        if (configuration.GetValue<bool>("UmbracoAppHost:Upgrade:ReportOnly"))
            report.AddAlert("warning", "upgrade-report-only", "Upgrade dry-run mode is enabled",
                "UmbracoAppHost:Upgrade:ReportOnly is true. Set it to false so future release upgrades can run.",
                highlightOnWelcome: true);

        if (instance is not null && HasUnattendedPasswordInInstanceSettings(instance.SettingsPath))
            report.AddAlert("warning", "unattended-password", "Initial unattended password is still stored in instance.json",
                "Umbraco:CMS:Unattended:UnattendedUserPassword is only needed during initial installation. Remove it from instance.json once administrator sign-in is confirmed.");

        if (instance is not null && USyncExportCoverage.ReadResult(instance.Root) is { Missing: > 0 } coverage)
            report.AddAlert("warning", "usync-coverage", "The next upgrade would stop for missing exports",
                $"{coverage.Missing} items have no file in the working uSync folder, including {string.Join(", ", coverage.Examples.Take(5))}. Run a full export in Settings → uSync.",
                highlightOnWelcome: true);

        if (backups.DatabaseBackupCount > 0)
            report.AddAlert("warning", "unencrypted-db-backups", "Unencrypted pre-upgrade SQLite backups remain on disk",
                $"{backups.DatabaseBackupCount} SQLite backup file(s) ({FormatSize(backups.DatabaseBackupBytes)}) remain in .apphost/database-backups/. They contain password hashes and 2FA secrets unencrypted; delete or archive them once the upgrade is verified.",
                highlightOnWelcome: true);

        if (backups.AppBackupCount > 5)
            report.AddAlert("warning", "app-backups", "Old application backups are accumulating",
                $"{backups.AppBackupCount} previous application folder(s) ({FormatSize(backups.AppBackupBytes)}) are in .apphost/backups/. Consider removing old backups or passing -KeepBackups to update-site.ps1.");

        if (hosting.Debug && !web.IsDevelopment())
            report.AddAlert("warning", "hosting-debug", "Umbraco hosting debug mode is enabled outside Development",
                "Set Umbraco:CMS:Hosting:Debug to false in instance.json on production or staging servers.");

        if (!web.IsDevelopment()
            && !configuration.GetValue<bool>("UmbracoAppHost:RedirectToHttps")
            && Uri.TryCreate(routing.UmbracoApplicationUrl, UriKind.Absolute, out var appUri)
            && appUri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            report.AddAlert("info", "https-redirect", "HTTP-to-HTTPS redirection is disabled",
                "UmbracoApplicationUrl uses HTTPS, but UmbracoAppHost:RedirectToHttps is false. Enable it in instance.json if the site also accepts plain HTTP traffic.");

        IisPoolSettings.AddAlerts(report);

        if (deployment is { Committed: false })
            report.AddAlert("warning", "uncommitted-build", "Running a build made from uncommitted source changes",
                $"Build {deployment.Build} includes uncommitted changes from: {string.Join(", ", deployment.Sources.Where(s => s.WorkingTreeChanges).Select(s => s.Name))}.");

        if (deployment is { StaleDlls.Count: > 0 })
            report.AddAlert("warning", "stale-dlls", "Unexpected DLL files found in the application folder",
                $"Found {deployment.StaleDlls.Count} DLL file(s) not listed in .apphost/instance.json (including {string.Join(", ", deployment.StaleDlls.Take(5))}). This can happen after a manual copy over app/ without removing files from a previous version.",
                highlightOnWelcome: true);
    }

    internal static bool HasUnattendedPasswordInInstanceSettings(string settingsPath)
    {
        try
        {
            if (!File.Exists(settingsPath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (doc.RootElement.TryGetProperty("Umbraco", out var umb)
                && umb.TryGetProperty("CMS", out var cms)
                && cms.TryGetProperty("Unattended", out var unattended)
                && unattended.TryGetProperty("UnattendedUserPassword", out var pwd)
                && pwd.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(pwd.GetString()))
                return true;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return false;
    }

    internal static bool RemoveUnattendedPasswordFromInstanceSettings(string settingsPath)
    {
        if (!File.Exists(settingsPath)) return false;
        var root = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
        if (root?["Umbraco"]?["CMS"]?["Unattended"] is not JsonObject unattended) return false;
        if (!unattended.Remove("UnattendedUserPassword")) return false;
        var temp = settingsPath + ".tmp-" + Path.GetRandomFileName();
        try
        {
            File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, settingsPath, overwrite: true);
            return true;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    internal static AppHostDeploymentInfo? ReadDeploymentInfo(string instanceRoot, string contentRoot)
    {
        var path = Path.Combine(instanceRoot, ".apphost", "instance.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            var build = root.TryGetProperty("build", out var b) ? b.GetString()
                : root.TryGetProperty("release", out var r) ? r.GetString() : null;
            var umbraco = root.TryGetProperty("umbraco", out var u) ? u.GetString() : null;
            var assembly = root.TryGetProperty("assembly", out var a) ? a.GetString() : null;
            var sources = new List<AppHostSourceCommit>();
            if (root.TryGetProperty("sources", out var src) && src.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in src.EnumerateArray())
                {
                    var sName = entry.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
                    var rev = entry.TryGetProperty("revision", out var sr) ? sr.GetString() : null;
                    var commit = entry.TryGetProperty("commit", out var sc) ? sc.GetString() : null;
                    var dirty = entry.TryGetProperty("workingTreeChanges", out var sw) && sw.ValueKind == JsonValueKind.True;
                    if (!string.IsNullOrWhiteSpace(sName)) sources.Add(new(sName, rev, commit, dirty));
                }
            }
            bool? committed = sources.Count == 0 ? null : sources.All(s => !s.WorkingTreeChanges);
            var staleDlls = new List<string>();
            if (root.TryGetProperty("appFiles", out var files) && files.ValueKind == JsonValueKind.Object && Directory.Exists(contentRoot))
            {
                var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in files.EnumerateObject()) known.Add(prop.Name);
                foreach (var dll in Directory.EnumerateFiles(contentRoot, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    var fileName = Path.GetFileName(dll);
                    if (!known.Contains(fileName)) staleDlls.Add(fileName);
                }
                staleDlls.Sort(StringComparer.OrdinalIgnoreCase);
            }
            return new AppHostDeploymentInfo(name, build, umbraco, assembly, committed, sources, staleDlls);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    internal static AppHostBackupInfo ReadBackupInfo(string instanceRoot)
    {
        var appCount = 0;
        long appBytes = 0;
        var appBackups = Path.Combine(instanceRoot, ".apphost", "backups");
        if (Directory.Exists(appBackups))
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(appBackups))
                {
                    appCount++;
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        try { appBytes += new FileInfo(file).Length; }
                        catch (IOException) { }
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var dbCount = 0;
        long dbBytes = 0;
        var dbBackups = Path.Combine(instanceRoot, ".apphost", "database-backups");
        if (Directory.Exists(dbBackups))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(dbBackups, "*.sqlite.db"))
                {
                    dbCount++;
                    try { dbBytes += new FileInfo(file).Length; }
                    catch (IOException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return new AppHostBackupInfo(appCount, appBytes, dbCount, dbBytes);
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):0.#} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):0.#} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:0.#} KB";
        return $"{bytes} B";
    }
}
