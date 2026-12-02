using System.Text.Json;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Services;
using uSync.BackOffice;
using uSync.Core;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallFiles
{
    internal sealed record CleanupReport(Guid[] Recycled, string[] SetAside);

    internal static async Task TidyAsync(IContentService contents, IContentTypeService types, string workingFolder,
        string reportFolder, Plan plan, CancellationToken ct, ILogger? logger = null)
    {
        var recycle = plan.RecycleKeys.ToHashSet();
        foreach (var parent in plan.OriginalParents.GroupBy(pair => pair.Value))
        {
            ct.ThrowIfCancellationRequested();
            if (contents.GetById(parent.Key) is null)
                foreach (var child in parent) recycle.Add(child.Key);
        }
        foreach (var key in recycle)
        {
            ct.ThrowIfCancellationRequested();
            var page = contents.GetById(key) ?? throw new InvalidOperationException($"uSync did not restore the orphaned page {key}.");
#pragma warning disable CS0618 // The content service moves the subtree and publishes its trash notifications.
            if (!page.Trashed && !contents.MoveToRecycleBin(page).Success)
                throw new InvalidOperationException($"Umbraco could not move orphaned page {page.Name} ({key}) to the recycle bin.");
#pragma warning restore CS0618
            logger?.LogInformation("Missing parent after reinstall. Moved {Page} ({Key}) to the recycle bin.", page.Name, key);
        }
        var setAside = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(workingFolder))!, "uSync-set-aside");
        var moved = new List<string>();
        foreach (var item in plan.SetAside)
        {
            ct.ThrowIfCancellationRequested();
            if (await types.GetAsync(item.TypeKey) is not null || types.Get(item.TypeAlias) is not null)
                throw new InvalidOperationException($"Cannot set aside {item.File}: the document type {item.TypeAlias} is installed.");
            var source = Path.Combine(workingFolder, item.File);
            var target = Path.GetFullPath(Path.Combine(setAside, item.File));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (File.Exists(target) && File.Exists(source))
            {
                if (!File.ReadAllBytes(target).AsSpan().SequenceEqual(File.ReadAllBytes(source)))
                    target = Path.GetFullPath(Path.Combine(setAside, Path.GetFileName(reportFolder), item.File));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            }
            if (File.Exists(source)) File.Move(source, target, overwrite: true);
            if (!File.Exists(target)) throw new FileNotFoundException($"Could not preserve {item.File} for document type {item.TypeAlias}.");
            moved.Add(target);
            logger?.LogInformation("Set aside {File} ({Key}): its document type {Type} was retired.", target, item.Key, item.TypeAlias);
        }
        Directory.CreateDirectory(reportFolder);
        var report = JsonSerializer.Serialize(new CleanupReport(recycle.ToArray(), moved.ToArray()), new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(reportFolder, "content-restore.json"), report, ct);
    }
}

/// <summary>uSync logs first-boot failures and can complete the migration even when the import failed.</summary>
internal sealed class ReinstallImportMonitor : INotificationAsyncHandler<uSyncImportCompletedNotification>
{
    private bool active;
    private bool completed;
    private readonly List<uSyncAction> failures = [];

    internal void Begin()
    {
        failures.Clear();
        completed = false;
        active = true;
    }

    public Task HandleAsync(uSyncImportCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (active)
        {
            completed = true;
            failures.AddRange(notification.Actions.Where(a => (!a.Success || a.Change is ChangeType.Fail or ChangeType.ImportFail or ChangeType.ParentMissing)
                && a.Message != AppBlocksDefinitionImport.Skipped));
        }
        return Task.CompletedTask;
    }

    internal void Verify(ReinstallFiles.Plan? plan = null)
    {
        active = false;
        if (!completed) throw new InvalidOperationException("uSync did not report a completed first-boot import.");
        var unexpected = failures.Where(action => !ExpectedDuringReinstall(action, plan)).ToArray();
        if (unexpected.Length > 0) throw new InvalidOperationException("uSync could not restore the site: " +
            string.Join(Environment.NewLine, unexpected.Select(a => $"{a.ItemType} {a.Name} ({a.Key}, {a.FileName}): {a.Message ?? a.Exception?.Message}")));
    }

    private static bool ExpectedDuringReinstall(uSyncAction action, ReinstallFiles.Plan? plan)
    {
        if (plan is null) return false;
        if (action.Change == ChangeType.ParentMissing && plan.RecycleKeys.Contains(action.Key)) return true;
        var file = action.FileName?.Replace('\\', '/');
        return plan.SetAside.Any(item => item.Key == action.Key || file is not null &&
            (file.Equals(item.File, StringComparison.OrdinalIgnoreCase) || file.EndsWith("/" + item.File, StringComparison.OrdinalIgnoreCase)));
    }
}
