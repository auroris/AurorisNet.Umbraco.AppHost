using System.Net;
using AurorisNet.AppBlocks.Setup;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.HealthChecks;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using uSync.BackOffice.Configuration;
using uSync.BackOffice.Services;

namespace UmbracoAppHost.Hosting;

[HealthCheck("3e982076-dd64-4fae-9bbb-156d1230b257", "uSync export coverage", Group = "AppHost",
    Description = "Checks the working uSync folder for site-owned pages, media and Library items and reports content moved by the latest reinstall.")]
public sealed class USyncExportHealthCheck(IServiceScopeFactory scopes) : HealthCheck
{
    public override async Task<IEnumerable<HealthCheckStatus>> GetStatusAsync()
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var settings = services.GetRequiredService<IOptions<uSyncSettings>>().Value;
        var files = services.GetRequiredService<ISyncFileService>();
        var entities = services.GetRequiredService<IEntityService>();
        var records = services.GetRequiredService<IKeyValueService>().FindByKeyPrefix(OwnedNodeInstaller.KeyPrefix);
        var owned = new HashSet<Guid>();
        if (records is not null)
            foreach (var record in records.Keys)
                if (Guid.TryParse(record.AsSpan(OwnedNodeInstaller.KeyPrefix.Length), out var key)) owned.Add(key);

        var results = new List<HealthCheckStatus>();
        var instance = services.GetService<AppHostInstance>();
        await using var db = instance is null ? null : await services.GetRequiredService<ReinstallDatabase>().OpenAsync(default);
        var installation = db is null ? null : await ReinstallDatabase.ReadAsync(db, await ReinstallDatabase.TableNamesAsync(db, default), default);
        var shipped = installation?.Manifest?.RegisteredKeys.ToHashSet() ?? USyncExportLedger.AppHost.Select(entry => entry.Key).ToHashSet();
        if (installation?.Report is { } report)
            foreach (var (name, entries) in report.Lists().Where(list => list.Entries.Length > 0))
                results.Add(new HealthCheckStatus(WebUtility.HtmlEncode($"Last reinstall — {name}: {string.Join(", ", entries)}")) { ResultType = StatusResultType.Warning });
        foreach (var (kind, objectType, label) in new[] {
            ("Content", UmbracoObjectTypes.Document, "Pages"), ("Media", UmbracoObjectTypes.Media, "Media"), ("Element", UmbracoObjectTypes.Element, "Library") })
        {
            try
            {
                var folder = Path.Combine(settings.RootFolder, kind);
                var exported = new HashSet<Guid>();
                foreach (var path in files.GetFiles(folder, $"*.{settings.DefaultExtension}", true))
                {
                    var root = await files.LoadXElementAsync(path);
                    if (root?.Name == kind && Guid.TryParse((string?)root.Attribute("Key"), out var key)) exported.Add(key);
                }
                var missing = 0;
                var checkedItems = 0;
                var examples = new List<string>();
                const int pageSize = 500;
                for (var page = 0; ; page++)
                {
                    var batch = entities.GetPagedDescendants(objectType, page, pageSize, out var total, includeTrashed: false).ToArray();
                    foreach (var entity in batch)
                    {
                        if (owned.Contains(entity.Key) || (kind != "Element" && shipped.Contains(entity.Key))) continue;
                        checkedItems++;
                        if (exported.Contains(entity.Key)) continue;
                        missing++;
                        if (examples.Count < 5) examples.Add($"{entity.Name} ({entity.Key:D})");
                    }
                    if (batch.Length == 0 || (page + 1L) * pageSize >= total) break;
                }
                var message = missing == 0
                    ? $"{label} — All {checkedItems} checked items have a matching export in the working folder."
                    : $"{label} — {missing} of {checkedItems} checked items lack a matching export in the working folder. " +
                      $"Missing items include {string.Join(", ", examples)}. Run a full export in Settings → uSync to capture the site's current items.";
                results.Add(new HealthCheckStatus(WebUtility.HtmlEncode(message)) {
                    ResultType = missing == 0 ? StatusResultType.Success : StatusResultType.Warning,
                });
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                results.Add(new HealthCheckStatus(WebUtility.HtmlEncode($"{label} — The export check could not finish. {error.Message}")) {
                    ResultType = StatusResultType.Error,
                });
            }
        }
        return results;
    }
}
