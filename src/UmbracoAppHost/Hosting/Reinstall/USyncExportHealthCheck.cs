using System.Net;
using Umbraco.Cms.Core.HealthChecks;

namespace UmbracoAppHost.Hosting;

[HealthCheck("3e982076-dd64-4fae-9bbb-156d1230b257", "uSync export coverage", Group = "AppHost",
    Description = "Checks the working uSync folder for site-owned pages, media and Library items and reports content moved by the latest reinstall.")]
public sealed class USyncExportHealthCheck(IServiceScopeFactory scopes) : HealthCheck
{
    public override async Task<IEnumerable<HealthCheckStatus>> GetStatusAsync()
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var results = new List<HealthCheckStatus>();
        var database = services.GetService<ReinstallDatabase>();
        await using var db = database is null ? null : await database.OpenAsync(default);
        var installation = db is null ? null : await ReinstallDatabase.ReadAsync(db, await ReinstallDatabase.TableNamesAsync(db, default), default);
        if (installation?.Report is { } report)
            foreach (var (name, entries) in report.Lists().Where(list => list.Entries.Length > 0))
                results.Add(new HealthCheckStatus(WebUtility.HtmlEncode($"Last reinstall — {name}: {string.Join(", ", entries)}")) { ResultType = StatusResultType.Warning });
        foreach (var (kind, count, missing, error) in await services.GetRequiredService<USyncExportCoverage>().CheckAsync(default))
        {
            var message = error is not null ? $"{kind.Label} — The export check could not finish. {error.Message}"
                : missing.Length == 0 ? $"{kind.Label} — All {count} checked items have a matching export in the working folder."
                : $"{kind.Label} — {missing.Length} of {count} checked items lack a matching export in the working folder. " +
                  $"Missing items include {string.Join(", ", missing.Take(5).Select(item => $"{item.Name} ({item.Key:D})"))}. Run a full export in Settings → uSync to capture the site's current items.";
            results.Add(new HealthCheckStatus(WebUtility.HtmlEncode(message)) {
                ResultType = error is not null ? StatusResultType.Error : missing.Length == 0 ? StatusResultType.Success : StatusResultType.Warning,
            });
        }
        return results;
    }
}
