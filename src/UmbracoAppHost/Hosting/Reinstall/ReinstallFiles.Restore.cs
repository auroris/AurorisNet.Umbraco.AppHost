using System.Xml.Linq;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Services;
using uSync.BackOffice;
using uSync.BackOffice.Services;
using uSync.Core;

namespace UmbracoAppHost.Hosting;

internal sealed record ReinstallReport(
    string[] UnprotectedPages, string[] SkippedStartNodes, string[] Recycled, string[] SetAside,
    string[] FailedImports, string[] SkippedAccess, string[] SkippedPermissions, string[] SkippedLanguages,
    string[] SkippedMembers, string[] MembersWithDefaultType, string[] DiscardedPropertyValues,
    string[] DiscardedShippedPageRules)
{
    /// <summary>Items whose approved version could not be published again. A property, so that a report recorded before it existed reads as empty.</summary>
    public string[] UnpublishedPages { get; init; } = [];

    internal IEnumerable<(string Name, string[] Entries)> Lists()
    {
        yield return (nameof(UnprotectedPages), UnprotectedPages);
        yield return (nameof(SkippedStartNodes), SkippedStartNodes);
        yield return (nameof(Recycled), Recycled);
        yield return (nameof(SetAside), SetAside);
        yield return (nameof(FailedImports), FailedImports);
        yield return (nameof(SkippedAccess), SkippedAccess);
        yield return (nameof(SkippedPermissions), SkippedPermissions);
        yield return (nameof(SkippedLanguages), SkippedLanguages);
        yield return (nameof(SkippedMembers), SkippedMembers);
        yield return (nameof(MembersWithDefaultType), MembersWithDefaultType);
        yield return (nameof(DiscardedPropertyValues), DiscardedPropertyValues);
        yield return (nameof(DiscardedShippedPageRules), DiscardedShippedPageRules);
        yield return (nameof(UnpublishedPages), UnpublishedPages);
    }
}

internal static partial class ReinstallFiles
{
    internal static async Task<ReinstallReport> TidyAsync(IContentService contents, IEntityService entities, string workingFolder,
        Manifest shipped, ReinstallReport report, CancellationToken ct, ILogger logger)
    {
        var recycled = new List<string>();
        var moved = new List<string>();
        var root = Directory.GetParent(workingFolder)!.FullName;
        var setAside = Path.Combine(root, "uSync-set-aside");
        var keys = shipped.RegisteredKeys.ToHashSet();
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
        var files = new[] { "Content", "Media", "Element" }.Select(name => Path.Combine(workingFolder, name))
            .Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*.config", options)).ToArray();
        foreach (var source in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var xml = XElement.Load(source);
                if (xml.Name.LocalName is not ("Content" or "Media" or "Element") || (Guid?)xml.Attribute("Key") is not { } key || keys.Contains(key)) continue;
                if (!entities.Exists(key))
                {
                    var relative = Path.GetRelativePath(workingFolder, source);
                    var target = Path.Combine(setAside, relative);
                    if (File.Exists(target) && !Enumerable.SequenceEqual(await File.ReadAllBytesAsync(source, ct), await File.ReadAllBytesAsync(target, ct)))
                        target = Path.Combine(setAside, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"), relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if (File.Exists(target) && Enumerable.SequenceEqual(await File.ReadAllBytesAsync(source, ct), await File.ReadAllBytesAsync(target, ct)))
                        File.Delete(source);
                    else File.Move(source, target);
                    moved.Add(Path.GetRelativePath(root, target));
                    continue;
                }
                if (xml.Name != "Content" || contents.GetById(key) is not { Trashed: false } page ||
                    (Guid?)xml.Element("Info")?.Element("Parent")?.Attribute("Key") is not { } parent) continue;
#pragma warning disable CS0618 // Umbraco moves the subtree and raises its normal notifications.
                if (parent != Guid.Empty && !entities.Exists(parent))
                {
                    if (contents.MoveToRecycleBin(page).Success) recycled.Add($"{page.Name} ({key}): missing parent {parent}");
                    else logger.LogWarning("Umbraco refused to recycle {Name} ({Key})", page.Name, key);
                }
                else
                {
                    var parentId = parent == Guid.Empty ? Constants.System.Root : contents.GetById(parent)?.Id;
                    if (parentId is null || (page.ParentId != parentId && !contents.Move(page, parentId.Value).Success))
                        logger.LogWarning("Umbraco could not move {Name} ({Key}) under {Parent}", page.Name, key, parent);
                }
#pragma warning restore CS0618
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "Could not tidy {File} after reinstall", source);
            }
        }
        return report with { Recycled = [.. recycled], SetAside = [.. moved] };
    }
}

/// <summary>uSync logs first-boot failures and can complete the migration even when the import failed.</summary>
internal sealed class ReinstallImportMonitor(ISyncEventService uSync, ILogger<ReinstallImportMonitor> logger, string skippedImportMessage) : INotificationAsyncHandler<uSyncImportCompletedNotification>
{
    private bool active;
    private bool completed;
    private readonly List<uSyncAction> failures = [];

    internal void Begin()
    {
        failures.Clear();
        completed = false;
        active = true;
        // AppBlocks installs its definitions before the import. Exporting them would replace the release's own files that wait for the
        // import, such as the page grid's. uSync's import ends the pause.
        uSync.Pause();
    }

    public Task HandleAsync(uSyncImportCompletedNotification notification, CancellationToken cancellationToken)
    {
        if (active)
        {
            completed = true;
            failures.AddRange(notification.Actions.Where(a => (!a.Success || a.Change is ChangeType.Fail or ChangeType.ImportFail or ChangeType.ParentMissing)
                && a.Message != skippedImportMessage));
        }
        return Task.CompletedTask;
    }

    internal string[] Verify(ReinstallFiles.Manifest shipped)
    {
        active = false;
        if (!completed) throw new InvalidOperationException("uSync did not report a completed first-boot import.");
        var keys = shipped.RegisteredKeys.ToHashSet();
        static string Describe(uSyncAction action) => $"{action.Name} ({action.Key}): {action.FileName} {action.Message ?? action.Exception?.Message}";
        var fatal = failures.Where(a => keys.Contains(a.Key)).Select(Describe).ToArray();
        if (fatal.Length != 0) throw new InvalidOperationException("uSync could not restore the site: " + string.Join(Environment.NewLine, fatal));
        var skipped = failures.Select(Describe).ToArray();
        foreach (var item in skipped) logger.LogWarning("uSync import failed: {Item}", item);
        return skipped;
    }
}
