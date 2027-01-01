using System.Text.Json;
using AurorisNet.AppBlocks.Setup;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;
using uSync.BackOffice.Configuration;
using uSync.BackOffice.Services;
using uSync.BackOffice.SyncHandlers.Models;
using uSync.Core;
using File = System.IO.File;

namespace UmbracoAppHost.Hosting;

/// <summary>Compares the site's own pages, media, Library items and page blueprints with the working uSync folder, which an upgrade rebuilds the site from.</summary>
internal sealed class USyncExportCoverage(IOptions<uSyncSettings> settings, ISyncFileService files, IEntityService entities, IKeyValueService keyValues,
    ReinstallBaseline baseline, ISyncHandlerFactory handlers, ISyncEventService uSync, ReinstallDatabase? database = null)
{
    /// <summary>The result of the last background check, which update-site.ps1 reads before it replaces the application.</summary>
    internal const string ResultFile = "usync-coverage.json";

    internal sealed record Kind(string Label, string Folder, string Root, UmbracoObjectTypes Type);
    internal sealed record Item(string Kind, Guid Key, string? Name);
    internal sealed record Section(Kind Kind, int Checked, Item[] Missing, Exception? Error = null);
    internal sealed record Result(DateTime CheckedUtc, int Missing, string[] Examples);

    private static readonly Kind[] Kinds = [
        new("Pages", "Content", "Content", UmbracoObjectTypes.Document), new("Media", "Media", "Media", UmbracoObjectTypes.Media),
        new("Library", "Element", "Element", UmbracoObjectTypes.Element), new("Blueprints", "Blueprints", "Content", UmbracoObjectTypes.DocumentBlueprint)];

    internal async Task<Section[]> CheckAsync(CancellationToken ct)
    {
        var owned = new HashSet<Guid>();
        foreach (var record in keyValues.FindByKeyPrefix(OwnedNodeInstaller.KeyPrefix)?.Keys ?? [])
            if (Guid.TryParse(record.AsSpan(OwnedNodeInstaller.KeyPrefix.Length), out var key)) owned.Add(key);
        await using var db = database is null ? null : await database.OpenAsync(ct);
        var installation = db is null ? null : await ReinstallDatabase.ReadAsync(db, await ReinstallDatabase.TableNamesAsync(db, ct), ct);
        var shipped = installation?.Manifest?.RegisteredKeys.ToHashSet() ?? baseline.Keys;
        var sections = new List<Section>();
        foreach (var kind in Kinds)
        {
            try { sections.Add(await CheckAsync(kind, owned, shipped, ct)); }
            catch (Exception error) when (error is not OperationCanceledException) { sections.Add(new(kind, 0, [], error)); }
        }
        return [.. sections];
    }

    private async Task<Section> CheckAsync(Kind kind, HashSet<Guid> owned, HashSet<Guid> shipped, CancellationToken ct)
    {
        var exported = new HashSet<Guid>();
        foreach (var path in files.GetFiles(Path.Combine(settings.Value.RootFolder, kind.Folder), $"*.{settings.Value.DefaultExtension}", true))
        {
            ct.ThrowIfCancellationRequested();
            var root = await files.LoadXElementAsync(path);
            if (root?.Name == kind.Root && Guid.TryParse((string?)root.Attribute("Key"), out var key)) exported.Add(key);
        }
        var (count, missing) = (0, new List<Item>());
        const int pageSize = 500;
        for (var page = 0; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            var batch = entities.GetPagedDescendants(kind.Type, page, pageSize, out var total, includeTrashed: false).ToArray();
            foreach (var entity in batch)
            {
                if (owned.Contains(entity.Key) || (kind.Type != UmbracoObjectTypes.Element && shipped.Contains(entity.Key))) continue;
                count++;
                if (!exported.Contains(entity.Key)) missing.Add(new(kind.Label, entity.Key, entity.Name));
            }
            if (batch.Length == 0 || (page + 1L) * pageSize >= total) return new(kind, count, [.. missing]);
        }
    }

    /// <summary>Exports what has no export. uSync writes no file for an item that an import or a package created.</summary>
    internal async Task<int> ExportAsync(IEnumerable<Section> sections, ILogger logger, CancellationToken ct)
    {
        var written = 0;
        foreach (var section in sections.Where(section => section.Missing.Length > 0))
        {
            var entity = section.Kind.Type.GetUdiType();
            if (handlers.GetValidHandlerByEntityType(entity, new SyncHandlerOptions { Action = HandlerActions.Export }) is not { } handler) continue;
            string[] folder = [Path.Combine(settings.Value.RootFolder, handler.Handler.DefaultFolder)];
            foreach (var item in section.Missing)
            {
                ct.ThrowIfCancellationRequested();
                // An import that runs now would leave a half-written item behind. The next check exports it.
                if (uSync.IsPaused) return written;
                try
                {
                    var actions = await handler.Handler.ExportAsync(new GuidUdi(entity, item.Key), folder, handler.Settings);
                    if (actions.Any(action => action.Success && action.Change > ChangeType.NoChange)) written++;
                }
                catch (Exception error) when (error is not OperationCanceledException) { logger.LogWarning(error, "Could not export {Kind} {Name} ({Key})", item.Kind, item.Name, item.Key); }
            }
        }
        return written;
    }

    internal static Result? ReadResult(string instanceRoot)
    {
        try { return JsonSerializer.Deserialize<Result>(File.ReadAllText(Path.Combine(instanceRoot, ".apphost", ResultFile)), JsonSerializerOptions.Web); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static void WriteResult(string instanceRoot, IEnumerable<Section> sections)
    {
        var missing = sections.SelectMany(section => section.Missing).ToArray();
        var file = Path.Combine(instanceRoot, ".apphost", ResultFile);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(
            new Result(DateTime.UtcNow, missing.Length, [.. missing.Take(20).Select(item => $"{item.Kind}: {item.Name} ({item.Key})")]), JsonSerializerOptions.Web));
        File.Move(file + ".tmp", file, overwrite: true);
    }
}

/// <summary>Keeps the working uSync folder complete while the site runs, so that the next upgrade does not stop for a missing export.</summary>
internal sealed class USyncExportKeeper(IServiceScopeFactory scopes, StartupGate gate, AppHostInstance instance, IConfiguration configuration,
    ILogger<USyncExportKeeper> logger) : BackgroundService
{
    internal const string Setting = "UmbracoAppHost:ExportMissing";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue(Setting, true)) return;
        try
        {
            await gate.WaitAsync();
            using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
            do
            {
                try { await RunAsync(stoppingToken); }
                catch (Exception error) when (error is not OperationCanceledException) { logger.LogWarning(error, "Could not check the working uSync folder"); }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) { }
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        if (scope.ServiceProvider.GetRequiredService<IRuntimeState>().Level != RuntimeLevel.Run) return;
        var coverage = scope.ServiceProvider.GetRequiredService<USyncExportCoverage>();
        var sections = await coverage.CheckAsync(ct);
        if (sections.Any(section => section.Missing.Length > 0))
        {
            var written = await coverage.ExportAsync(sections, logger, ct);
            if (written > 0) logger.LogInformation("Exported {Count} items that the working uSync folder lacked.", written);
            sections = await coverage.CheckAsync(ct);
        }
        USyncExportCoverage.WriteResult(instance.Root, sections);
    }
}
