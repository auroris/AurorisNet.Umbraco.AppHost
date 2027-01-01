using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AurorisNet.AppBlocks.Documents;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.HealthChecks;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class OperationalCareTests
{
    [Fact]
    public async Task Instance_lock_retries_briefly_to_survive_IIS_overlapped_recycles()
    {
        var state = Directory.CreateTempSubdirectory("apphost-lock-retry-").FullName;
        try
        {
            var lockPath = Path.Combine(state, "run.lock");
            var first = File.Open(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            var release = Task.Run(async () =>
            {
                await Task.Delay(350, TestContext.Current.CancellationToken);
                first.Dispose();
            }, TestContext.Current.CancellationToken);
            using var acquired = InstanceConfiguration.AcquireLease(state, TimeSpan.FromSeconds(3));
            await release;
            Assert.True(File.Exists(Path.Combine(state, "run.owner.json")));
            Assert.Contains("PID", InstanceConfiguration.DescribeLeaseOwner(state) ?? "");
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public void Instance_lock_failure_reports_owner_in_detail_and_advises_disabling_overlapped_recycling()
    {
        var state = Directory.CreateTempSubdirectory("apphost-lock-fail-").FullName;
        try
        {
            using var held = InstanceConfiguration.AcquireLease(state, TimeSpan.Zero);
            var error = Assert.Throws<StartupFailure>(() => InstanceConfiguration.AcquireLease(state, TimeSpan.Zero));
            Assert.Contains("PID", error.Message);
            var problem = Assert.Single(error.Problems);
            Assert.Contains("Overlapped Recycling", problem.Remedy);
        }
        finally
        {
            Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public void Missing_InstanceRoot_detects_parent_site_folder_when_running_from_app_subfolder()
    {
        var site = Directory.CreateTempSubdirectory("apphost-site-").FullName;
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(site, "app")).FullName;
            // Without instance.json or .apphost/instance.json in parent, default stays under App_Data.
            Assert.Equal(Path.Combine(app, "App_Data", "UmbracoAppHost"), InstanceConfiguration.ResolveInstanceRoot(null, app));

            File.WriteAllText(Path.Combine(site, "instance.json"), "{}");
            Assert.Equal(site, InstanceConfiguration.ResolveInstanceRoot(null, app));
            // An instance that keeps its settings in its state folder is found the same way.
            File.Move(Path.Combine(site, "instance.json"), Path.Combine(Directory.CreateDirectory(Path.Combine(site, ".apphost")).FullName, "instance.json"));
            Assert.Equal(site, InstanceConfiguration.ResolveInstanceRoot(null, app));
            Assert.Equal(site, InstanceConfiguration.ResolveInstanceRoot(" ", app + Path.DirectorySeparatorChar));
            // Explicit InstanceRoot always wins.
            var custom = Path.Combine(site, "custom");
            Assert.Equal(custom, InstanceConfiguration.ResolveInstanceRoot(custom, app));
        }
        finally
        {
            Directory.Delete(site, recursive: true);
        }
    }

    [Fact]
    public void Invalid_appsettings_remedy_names_the_file_and_line_without_leaking_paths()
    {
        var inner = new JsonException("Bad token", path: null, lineNumber: 11, bytePositionInLine: 4);
        var error = new InvalidDataException("Could not parse the JSON file 'C:\\secret\\path\\appsettings.Production.json'.", inner);
        var problem = AppHostStartup.DescribeInvalidAppSettings(error);
        Assert.Contains("appsettings JSON", problem.Remedy);
        Assert.Contains("appsettings.Production.json", problem.Remedy);
        Assert.Contains("line 12", problem.Remedy);
        Assert.DoesNotContain("C:\\secret", problem.Remedy);
    }

    [Fact]
    public void IIS_subpath_mount_without_virtual_path_configuration_blocks_startup_with_remedy()
    {
        var report = new AppHostStartupReport();
        SiteHosting.CheckAddresses(new WebRoutingSettings(), virtualPath: null, bindings: null, iisPath: "/portal", NullLogger.Instance, report);
        var problem = Assert.Single(report.Problems);
        Assert.Contains("sub-path", problem.Description);
        Assert.Contains("/portal/", problem.Remedy);

        var okReport = new AppHostStartupReport();
        SiteHosting.CheckAddresses(new WebRoutingSettings { UmbracoApplicationUrl = "https://intranet.example.org/portal/" },
            virtualPath: "/portal", bindings: null, iisPath: "/portal", NullLogger.Instance, okReport);
        Assert.Empty(okReport.Problems);
    }

    [Fact]
    public void Posture_alerts_detect_recovery_flags_unencrypted_backups_uncommitted_builds_and_stale_dlls()
    {
        var root = Directory.CreateTempSubdirectory("apphost-posture-").FullName;
        try
        {
            var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            var state = Directory.CreateDirectory(Path.Combine(root, ".apphost")).FullName;
            Directory.CreateDirectory(Path.Combine(state, "database-backups"));
            for (var i = 0; i < 6; i++) Directory.CreateDirectory(Path.Combine(state, "backups", $"old-{i}"));
            File.WriteAllText(Path.Combine(state, "database-backups", "Umbraco-20261203.sqlite.db"), "db");
            File.WriteAllText(Path.Combine(state, "usync-coverage.json"), """{ "checkedUtc": "2026-12-31T08:00:00Z", "missing": 2, "examples": ["Media: diagrams"] }""");
            File.WriteAllText(Path.Combine(app, "Live.dll"), "live");
            File.WriteAllText(Path.Combine(app, "LeftoverPlugin.dll"), "stale");
            File.WriteAllText(Path.Combine(state, "instance.json"), """
                {
                  "name": "Portal",
                  "build": "20261203-abc",
                  "umbraco": "18.0.0",
                  "assembly": "Live.dll",
                  "sources": [{ "name": "AppHost", "revision": "abc1234", "workingTreeChanges": true }],
                  "appFiles": { "Live.dll": "0000" }
                }
                """);
            var settingsPath = Path.Combine(root, "instance.json");
            File.WriteAllText(settingsPath, """
                {
                  "Umbraco": {
                    "CMS": {
                      "Global": { "Id": "11111111-1111-1111-1111-111111111111" },
                      "Unattended": {
                        "UnattendedUserEmail": "admin@portal.local",
                        "UnattendedUserPassword": "Start!SecretPassword99"
                      }
                    }
                  }
                }
                """);

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UmbracoAppHost:Upgrade:ReportOnly"] = "true",
            }).Build();

            using var lease = File.Open(Path.Combine(state, "run.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var instance = new AppHostInstance(root, settingsPath, lease);
            var deployment = AppHostSiteStatus.ReadDeploymentInfo(root, app);
            var backups = AppHostSiteStatus.ReadBackupInfo(root);
            var postureReport = new AppHostPostureReport();
            AppHostSiteStatus.CollectCoreAlerts(postureReport, config, new FakeEnvironment(app, "Production"), instance,
                new HostingSettings { Debug = true }, new WebRoutingSettings(), deployment, backups);

            var codes = postureReport.Alerts.Select(a => a.Code).ToHashSet();
            Assert.Contains("upgrade-report-only", codes);
            Assert.Contains("unattended-password", codes);
            Assert.Contains("unencrypted-db-backups", codes);
            Assert.Contains("app-backups", codes);
            Assert.Contains("Media: diagrams", Assert.Single(postureReport.Alerts, alert => alert.Code == "usync-coverage").Message);
            Assert.Contains("hosting-debug", codes);
            Assert.Contains("uncommitted-build", codes);
            Assert.Contains("stale-dlls", codes);
            Assert.Contains("LeftoverPlugin.dll", deployment!.StaleDlls);

            Assert.True(AppHostSiteStatus.HasUnattendedPasswordInInstanceSettings(settingsPath));
            Assert.True(AppHostSiteStatus.RemoveUnattendedPasswordFromInstanceSettings(settingsPath));
            Assert.False(AppHostSiteStatus.HasUnattendedPasswordInInstanceSettings(settingsPath));
            using var updated = JsonDocument.Parse(File.ReadAllText(settingsPath));
            Assert.Equal("admin@portal.local", updated.RootElement.GetProperty("Umbraco").GetProperty("CMS").GetProperty("Unattended").GetProperty("UnattendedUserEmail").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Posture_health_check_and_admin_status_endpoint_work_in_a_running_site()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly },
            TestContext.Current.CancellationToken);

        using (var scope = site.CreateScope())
        {
            // An unreachable Pressroom server is AppBlocks' Documents health line to report; this check must not probe or mention it.
            await scope.ServiceProvider.GetRequiredService<DocumentSettingsStore>().SaveConfigurationAsync(
                new SavePressroomConfiguration(null, "Posture probe", "http://127.0.0.1:9/"), TestContext.Current.CancellationToken);
            var check = Assert.Single(scope.ServiceProvider.GetRequiredService<HealthCheckCollection>().OfType<AppHostPostureHealthCheck>());
            var statuses = (await check.GetStatusAsync()).ToArray();
            Assert.NotEmpty(statuses);
            Assert.DoesNotContain(statuses, s => s.Message.Contains("Pressroom", StringComparison.OrdinalIgnoreCase)
                || s.Message.Contains("127.0.0.1:9", StringComparison.Ordinal));

            // Scrubbing UnattendedUserPassword via HealthCheckAction succeeds cleanly.
            var passwordWarning = statuses.FirstOrDefault(s => s.Actions?.Any(a => a.Alias == "removeUnattendedPassword") == true);
            Assert.NotNull(passwordWarning);
            var settings = Path.Combine(site.InstanceRoot, "instance.json");
            if (OperatingSystem.IsWindows())
            {
                var attributes = File.GetAttributes(settings);
                File.SetAttributes(settings, attributes | FileAttributes.ReadOnly);
                try
                {
                    var denied = check.ExecuteAction(passwordWarning.Actions!.First());
                    Assert.Equal(StatusResultType.Error, denied.ResultType);
                    Assert.Contains("server administrator", denied.Message);
                    Assert.Contains("Umbraco:CMS:Unattended:UnattendedUserPassword", denied.Message);
                    Assert.True(AppHostSiteStatus.HasUnattendedPasswordInInstanceSettings(settings));
                }
                finally { File.SetAttributes(settings, attributes); }
            }
            var actionResult = check.ExecuteAction(passwordWarning!.Actions!.First());
            Assert.Equal(StatusResultType.Success, actionResult.ResultType);
            Assert.False(AppHostSiteStatus.HasUnattendedPasswordInInstanceSettings(settings));
        }

        // Anonymous request to admin status endpoint is rejected.
        using (var anonymous = site.CreateClient())
        {
            using var denied = await anonymous.GetAsync("/umbraco/management/api/v1/apphost/status", TestContext.Current.CancellationToken);
            Assert.True(denied.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"Expected 401/403, got {denied.StatusCode}");
        }

        // Authenticated administrator receives the full status payload.
        using var admin = await site.SignInAsAdministratorAsync();
        using var ok = await admin.GetAsync("/umbraco/management/api/v1/apphost/status", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.True(ok.Headers.CacheControl?.NoStore);
        var payload = await ok.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Contains("Sqlite", payload.GetProperty("storageMode").GetString()!, StringComparison.OrdinalIgnoreCase);
        Assert.True(payload.GetProperty("activePlugins").GetArrayLength() >= 7);
        Assert.True(payload.GetProperty("activeThemes").GetArrayLength() >= 2);
    }

    private sealed class FakeEnvironment(string contentRoot, string environmentName) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Test";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = contentRoot;
        public string EnvironmentName { get; set; } = environmentName;
        public string WebRootPath { get; set; } = contentRoot;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
