using System.Net;
using AurorisNet.AppBlocks.Connections;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Server.IIS;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.HealthChecks;

namespace UmbracoAppHost.Hosting;

[HealthCheck("6b78d3c2-2d1b-4b6b-9f1a-0c8e7a94e512", "Operational posture", Group = "AppHost",
    Description = "Checks recovery settings, upgrade backups, initial credentials, IIS/URL configuration, stale application DLLs, registered AppBlocks database connectivity and active plugin dependencies. Pressroom servers and connection configuration issues appear under the AppBlocks \"Application blocks\" check.")]
public sealed class AppHostPostureHealthCheck(IServiceScopeFactory scopes) : HealthCheck
{
    private const string RemoveUnattendedPasswordAlias = "removeUnattendedPassword";

    public override async Task<IEnumerable<HealthCheckStatus>> GetStatusAsync()
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var configuration = services.GetRequiredService<IConfiguration>();
        var web = services.GetRequiredService<IWebHostEnvironment>();
        var instance = services.GetService<AppHostInstance>();
        var hosting = services.GetService<IOptions<HostingSettings>>()?.Value ?? new HostingSettings();
        var routing = services.GetService<IOptions<WebRoutingSettings>>()?.Value ?? new WebRoutingSettings();
        var iis = services.GetService<IServer>()?.Features.Get<IIISEnvironmentFeature>();
        var deployment = instance is null ? null : AppHostSiteStatus.ReadDeploymentInfo(instance.Root, web.ContentRootPath);
        var backups = instance is null ? new AppHostBackupInfo(0, 0, 0, 0) : AppHostSiteStatus.ReadBackupInfo(instance.Root);
        var posture = await AppHostSiteStatus.EvaluatePostureAsync(
            services, configuration, web, instance, hosting, routing, deployment, backups, includeNetworkProbes: true, CancellationToken.None);

        var results = new List<HealthCheckStatus>();

        if (posture.Alerts.Count == 0)
        {
            results.Add(new HealthCheckStatus("Configuration and hygiene: all operational posture checks passed.")
            {
                ResultType = StatusResultType.Success,
            });
        }
        else
        {
            foreach (var alert in posture.Alerts)
            {
                var status = new HealthCheckStatus(WebUtility.HtmlEncode($"{alert.Title}: {alert.Detail}"))
                {
                    ResultType = MapSeverity(alert.Severity),
                };
                if (alert.Code == "unattended-password" && instance is not null)
                {
                    status.Actions =
                    [
                        new HealthCheckAction(RemoveUnattendedPasswordAlias, Id)
                        {
                            Name = "Remove initial password",
                            Description = "Removes Umbraco:CMS:Unattended:UnattendedUserPassword from instance.json.",
                        },
                    ];
                }
                results.Add(status);
            }
        }

        // Surface IIS / URL warnings that otherwise only appear in startup logs.
        var addressLog = new CaptureLogger();
        SiteHosting.CheckAddresses(routing, hosting.ApplicationVirtualPath, configuration["urls"], iis?.ApplicationVirtualPath, addressLog);
        if (addressLog.Messages.Count == 0)
        {
            results.Add(new HealthCheckStatus("Addresses and hosting: public URL and virtual path configuration look consistent.")
            {
                ResultType = StatusResultType.Success,
            });
        }
        else
        {
            foreach (var warning in addressLog.Messages)
                results.Add(new HealthCheckStatus(WebUtility.HtmlEncode($"Addresses and hosting: {warning}")) { ResultType = StatusResultType.Warning });
        }

        // Open registered AppBlocks connections (look-only, short timeout). Configuration problems and Pressroom
        // servers are reported by AppBlocks' own "Application blocks" health check, not repeated here.
        var catalog = services.GetService<ConnectionCatalog>();
        if (catalog is not null)
            await CheckConnectionsAsync(catalog, results);

        // Include live dependency probes contributed by active plugins (e.g., Authentication OIDC authority).
        foreach (var probe in posture.Probes)
        {
            results.Add(new HealthCheckStatus(WebUtility.HtmlEncode($"{probe.Label}: {probe.Detail}"))
            {
                ResultType = MapSeverity(probe.Severity),
            });
        }

        return results;
    }

    public override HealthCheckStatus ExecuteAction(HealthCheckAction action)
    {
        if (action.Alias != RemoveUnattendedPasswordAlias)
            return new HealthCheckStatus("Unknown action.") { ResultType = StatusResultType.Error };
        using var scope = scopes.CreateScope();
        var instance = scope.ServiceProvider.GetService<AppHostInstance>();
        if (instance is null)
            return new HealthCheckStatus("This site runs without a managed instance.json file, so there is no initial password to remove.") { ResultType = StatusResultType.Warning };
        try
        {
            var removed = AppHostSiteStatus.RemoveUnattendedPasswordFromInstanceSettings(instance.SettingsPath);
            return new HealthCheckStatus(removed
                ? "Removed UnattendedUserPassword from instance.json."
                : "UnattendedUserPassword was already absent from instance.json.")
            {
                ResultType = StatusResultType.Success,
            };
        }
        catch (UnauthorizedAccessException)
        {
            return new HealthCheckStatus("Access denied. After confirming administrator sign-in, ask a server administrator to remove only "
                + "Umbraco:CMS:Unattended:UnattendedUserPassword from instance.json and run this check again. Keep IIS permissions unchanged.")
            {
                ResultType = StatusResultType.Error,
            };
        }
        catch (Exception error)
        {
            return new HealthCheckStatus(WebUtility.HtmlEncode($"Could not update instance.json: {error.Message}"))
            {
                ResultType = StatusResultType.Error,
            };
        }
    }

    private static StatusResultType MapSeverity(string severity) => severity switch
    {
        "error" => StatusResultType.Error,
        "warning" => StatusResultType.Warning,
        "success" => StatusResultType.Success,
        _ => StatusResultType.Info,
    };

    private static async Task CheckConnectionsAsync(ConnectionCatalog catalog, List<HealthCheckStatus> results)
    {
        var connections = catalog.List()
            .Where(c => !ConnectionCatalog.IsSystemConnection(c.Name))
            .ToArray();
        if (connections.Length == 0) return;

        var checkedCount = 0;
        var problemCount = 0;
        // A misconfigured connection is not opened; AppBlocks' health check already reports its problem.
        var skippedCount = 0;
        var notCreatedCount = 0;
        foreach (var info in connections)
        {
            if (!string.IsNullOrWhiteSpace(info.Problem))
            {
                skippedCount++;
                continue;
            }
            checkedCount++;
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await using var connection = catalog.Inspectable(info.Name);
                if (connection is SqliteConnection sqlite)
                {
                    var csb = new SqliteConnectionStringBuilder(sqlite.ConnectionString);
                    if (csb.Mode != SqliteOpenMode.Memory && !string.IsNullOrWhiteSpace(csb.DataSource)
                        && csb.DataSource != ":memory:" && !csb.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                        && !File.Exists(csb.DataSource))
                    {
                        notCreatedCount++;
                        continue;
                    }
                    csb.Mode = SqliteOpenMode.ReadOnly;
                    csb.Pooling = false;
                    sqlite.ConnectionString = csb.ToString();
                }
                await connection.OpenAsync(cts.Token);
            }
            catch (Exception error)
            {
                problemCount++;
                results.Add(new HealthCheckStatus(WebUtility.HtmlEncode($"Database '{info.Name}' ({info.DatabaseType}): could not connect: {error.Message}"))
                {
                    ResultType = StatusResultType.Warning,
                });
            }
        }
        var openedCount = checkedCount - problemCount - notCreatedCount;
        if (problemCount == 0 && openedCount > 0)
        {
            var notOpened = new List<string>();
            if (skippedCount > 0)
                notOpened.Add($"{skippedCount} misconfigured {(skippedCount == 1 ? "connection was" : "connections were")} not opened; see Connections in the AppBlocks \"Application blocks\" check");
            if (notCreatedCount > 0)
                notOpened.Add($"{notCreatedCount} SQLite database {(notCreatedCount == 1 ? "file does" : "files do")} not exist yet and {(notCreatedCount == 1 ? "was" : "were")} not opened");
            var message = notOpened.Count == 0
                ? $"Application databases: all {openedCount} configured {(openedCount == 1 ? "connection" : "connections")} responded."
                : $"Application databases: {openedCount} {(openedCount == 1 ? "connection" : "connections")} responded; {string.Join("; ", notOpened)}.";
            results.Add(new HealthCheckStatus(WebUtility.HtmlEncode(message))
            {
                ResultType = skippedCount == 0 ? StatusResultType.Success : StatusResultType.Info,
            });
        }
    }

    private sealed class CaptureLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Messages.Add(formatter(state, exception));
        }
    }
}
