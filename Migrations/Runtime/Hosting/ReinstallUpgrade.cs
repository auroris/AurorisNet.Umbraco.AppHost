using AurorisNet.AppBlocks.InteractiveReports.Reports;
using System.Reflection;
using System.Text.Json;
using AurorisNet.AppBlocks.Setup;
using Microsoft.AspNetCore.DataProtection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Hosting;

internal sealed record ReleaseApplication(Assembly Assembly);

/// <summary>One coordinator per running host. The instance lease serializes starts. An active pointer
/// is published only when the immutable restore inputs are on disk and the archive has been read back.</summary>
internal sealed class ReinstallUpgrade(IServiceScopeFactory scopes, IConfiguration configuration, IWebHostEnvironment web,
    ILogger<ReinstallUpgrade> logger)
{
    private sealed record Active(string Id, string Fingerprint, string Database, bool DropStarted);
    private string? journal;
    private string? state;
    private ReinstallFiles.Release? release;
    private ReinstallFiles.Plan? plan;
    private bool verifyFirstImport;
    private bool groupsRestored;
    private bool usersRestored;
    private volatile bool closed;
    internal bool Closed => closed;
    internal string? Journal => journal;

    internal async Task PrepareAsync(AppHostInstance instance, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        state = Path.Combine(instance.Root, ".apphost");
        var working = Path.Combine(instance.Root, "uSync");
        var activePath = Path.Combine(state, "upgrade", "active.json");
        var previousPath = Path.Combine(state, "installed-release.json");
        var dryRun = configuration.GetValue<bool>("UmbracoAppHost:Upgrade:ReportOnly");
        if (dryRun && File.Exists(activePath))
            throw InspectionUnavailable("An unfinished reinstall already has an active journal.",
                "Turn off UmbracoAppHost:Upgrade:ReportOnly and restart the same release to resume it.");
        var application = services.GetService<ReleaseApplication>()?.Assembly;
        release = ReinstallFiles.Compose(USyncFiles.HostExport(configuration, web.ContentRootPath, working), working,
            services.GetServices<ThemeLibrary>(), folder => ReinstallFiles.Tracker(services, folder), application,
            services.GetServices<PackageDefinitions>());
        var database = services.GetRequiredService<ReinstallDatabase>();
        var protection = services.GetRequiredService<IDataProtectionProvider>();
        await using var connection = await database.OpenAsync(ct);
        Active active;
        IReadOnlyDictionary<int, Guid> memberKeys;
        if (File.Exists(activePath))
        {
            closed = true;
            active = Read<Active>(activePath);
            if (!Guid.TryParseExact(active.Id, "N", out _) || active.Fingerprint != release.Fingerprint)
                throw new InvalidDataException("An unfinished reinstall belongs to a different release. Restart the release that opened the journal.");
            journal = Path.Combine(state, "upgrade", active.Id);
            if (connection is not null && !string.Equals(await ReinstallDatabase.IdentityAsync(connection, ct), active.Database, StringComparison.Ordinal))
                throw new InvalidDataException("The open upgrade journal belongs to a different CMS database.");
            if (connection is null && (instance.ManagedSqliteFile is null ||
                !string.Equals(active.Database, "sqlite/" + instance.ManagedSqliteFile, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("The open journal's CMS database is unavailable.");
            plan = Read<ReinstallFiles.Plan>(Path.Combine(journal, "files-plan.json"));
            memberKeys = ReinstallAccounts.ReadMemberKeys(journal, protection);
            CheckWorkingFolder(working);
        }
        else
        {
            var tables = connection is null ? [] : await ReinstallDatabase.TableNamesAsync(connection, ct);
            var installed = ReinstallDatabase.HasCms(tables);
            var previous = File.Exists(previousPath) ? Read<ReinstallFiles.Manifest>(previousPath) : null;
            if (!installed)
            {
                if (previous is not null)
                    throw new InvalidDataException("The instance records an installed release, but the CMS schema is missing.");
                if (dryRun)
                {
                    var error = InspectionUnavailable("There is no installed CMS to inspect.",
                        "Turn off UmbracoAppHost:Upgrade:ReportOnly to install the site.");
                    Write(Path.Combine(state, "upgrade", "inspection.json"), new { Release = release.Fingerprint, Problems = new[] { error.Message } });
                    throw error;
                }
                CheckWorkingFolder(working);
                ReinstallFiles.SeedWorkingCopy(release, working);
                verifyFirstImport = configuration.GetValue("uSync:Settings:ImportOnFirstBoot", true);
                if (verifyFirstImport) services.GetRequiredService<ReinstallImportMonitor>().Begin();
                return;
            }
            if (previous is not null && previous.Fingerprint == release.Fingerprint && !dryRun)
            {
                CheckWorkingFolder(working);
                release = null;
                return;
            }
            plan = await ReinstallFiles.InspectAsync(connection!, working, release, previous, ct);
            var problems = await database.InspectAsync(connection!, tables, ct);
            problems.AddRange(plan.Problems);
            Write(Path.Combine(state, "upgrade", "inspection.json"), new { Release = release.Fingerprint, Problems = problems, Files = plan });
            if (dryRun)
            {
                logger.LogInformation("Upgrade inspection reported {Count} problems. See .apphost/upgrade/inspection.json", problems.Count);
                release = null;
                return;
            }
            if (problems.Count != 0)
                throw new StartupFailure(new($"Reinstall inspection found {problems.Count} problems.",
                    "Read .apphost/upgrade/inspection.json. For missing page or media exports, use the previous build to run a full export in Settings → uSync, then retry."),
                    string.Join(Environment.NewLine, problems));
            if (!configuration.GetValue("Umbraco:CMS:Unattended:InstallUnattended", false) || !configuration.GetValue("uSync:Settings:ImportOnFirstBoot", true)
                || !string.Equals(configuration["uSync:Settings:FirstBootGroup"] ?? "All", "All", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Upgrade by reinstall requires unattended Umbraco installation and uSync's first-boot import with FirstBootGroup set to All.");
            CheckWorkingFolder(working);
            var id = Guid.NewGuid().ToString("N");
            journal = Path.Combine(state, "upgrade", id);
            Directory.CreateDirectory(journal);
            try
            {
                CopyTree(working, Path.Combine(journal, "working-original"));
                ReinstallFiles.Stage(Path.Combine(journal, "working-original"), Path.Combine(journal, "working-next"), release, plan);
                Write(Path.Combine(journal, "files-plan.json"), plan);
                Write(Path.Combine(journal, "release.json"), release.Manifest);
                memberKeys = await ReinstallAccounts.CaptureAsync(connection!, journal, protection, ct);
                foreach (var participant in Participants(services)) await participant.ExportAsync(journal, ct);
                database.Backup(connection!, journal);
                active = new(id, release.Fingerprint, await ReinstallDatabase.IdentityAsync(connection!, ct), false);
                Write(activePath, active);
            }
            catch
            {
                if (!File.Exists(activePath)) Directory.Delete(journal, true);
                throw;
            }
            closed = true;
        }

        if (!active.DropStarted)
        {
            await services.GetRequiredService<AppBlocksMemberTransition>().ApplyAsync(memberKeys, active.Database, ct);
            foreach (var participant in Participants(services)) await participant.ConvertMemberKeysAsync(memberKeys, ct);
            Write(activePath, active with { DropStarted = true });
        }
        // An interrupted replacement or partial install is replayed from the same export and staged files.
        var replacement = Path.Combine(journal, "working-install");
        if (Directory.Exists(replacement)) Directory.Delete(replacement, true);
        CopyTree(Path.Combine(journal, "working-next"), replacement);
        await database.DropAsync(connection, journal, ct);
        if (Directory.Exists(working)) Directory.Delete(working, true);
        Directory.Move(replacement, working);
        var temp = Path.Combine(web.ContentRootPath, "umbraco", "Data", "TEMP");
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        services.GetRequiredService<ReinstallImportMonitor>().Begin();
        verifyFirstImport = true;
    }

    internal void VerifyFirstImport(IServiceProvider services)
    {
        if (verifyFirstImport) services.GetRequiredService<ReinstallImportMonitor>().Verify(plan);
    }

    internal async Task RestoreUsersAsync(IServiceProvider services, CancellationToken ct)
    {
        if (closed && !usersRestored)
        {
            await ReinstallAccounts.RestoreUsersAsync(services, journal!, ct);
            usersRestored = true;
        }
    }

    internal async Task RestoreGroupsAsync(IServiceProvider services, CancellationToken ct)
    {
        if (closed && !groupsRestored)
        {
            await ReinstallAccounts.RestoreMemberGroupsAsync(services, journal!, ct);
            groupsRestored = true;
        }
    }

    internal async Task FinishAsync(IServiceProvider services, CancellationToken ct)
    {
        if (release is null || state is null) return;
        if (closed)
        {
            if (!groupsRestored || !usersRestored)
                throw new InvalidOperationException($"Account restore did not finish before the site started (users restored: {usersRestored}, member groups restored: {groupsRestored}). See the first-boot uSync log.");
            await ReinstallAccounts.RestoreMembersAndAccessAsync(services, journal!, ct);
            await ReinstallFiles.TidyAsync(services.GetRequiredService<IContentService>(), services.GetRequiredService<IContentTypeService>(),
                Path.Combine(Directory.GetParent(state)!.FullName, "uSync"), journal!, plan!, ct, logger);
            foreach (var participant in Participants(services)) await participant.RestoreAsync(journal!, ct);
        }
        if (verifyFirstImport) RebuildContentRelations(services, ct);
        Write(Path.Combine(state, "installed-release.json"), release.Manifest);
        if (closed)
        {
            Write(Path.Combine(journal!, "completed.json"), new { Release = release.Fingerprint, CompletedUtc = DateTimeOffset.UtcNow });
            File.Delete(Path.Combine(state, "upgrade", "active.json"));
            logger.LogInformation("Upgrade by reinstall completed. Journal: {Journal}", journal);
            closed = false;
        }
        release = null;
        verifyFirstImport = false;
    }

    private static void RebuildContentRelations(IServiceProvider services, CancellationToken ct)
    {
        // An imported page can link to a page that did not yet exist when Umbraco saved
        // its properties. Run Umbraco 18's own relation writer after all targets exist.
        // It exposes only the notification-handler contract. Calling that handler directly
        // avoids a second content version and avoids invoking unrelated save subscribers.
        var writer = services.GetServices<INotificationHandler<ContentSavedNotification>>().Single(handler =>
            handler.GetType().FullName == "Umbraco.Cms.Infrastructure.Persistence.Relations.ContentRelationsUpdate");
        var content = services.GetRequiredService<IContentService>();
        const int pageSize = 200;
        for (var page = 0; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            var items = content.GetPagedDescendants(Constants.System.Root, page, pageSize, out var total).ToArray();
            if (items.Length != 0) writer.Handle(new ContentSavedNotification(items, new EventMessages()));
            if (items.Length == 0 || (page + 1L) * pageSize >= total) return;
        }
    }

    private static IEnumerable<IAppHostUpgradeParticipant> Participants(IServiceProvider services)
    {
        var application = services.GetService<ReleaseApplication>()?.Assembly;
        var themes = services.GetServices<ThemeLibrary>().Select(theme => theme.Assembly).ToHashSet();
        int Order(IAppHostUpgradeParticipant participant)
        {
            var owner = participant.GetType().Assembly;
            if (owner == typeof(ReinstallUpgrade).Assembly) return 0;
            if (owner == application) return 3;
            return themes.Contains(owner) ? 2 : 1;
        }
        return services.GetServices<IAppHostUpgradeParticipant>().OrderBy(Order)
            .ThenBy(p => p.GetType().FullName, StringComparer.Ordinal);
    }

    internal static void CopyTree(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Cannot snapshot a linked uSync path: {entry.FullName}");
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo) CopyTree(entry.FullName, destination);
            else File.Copy(entry.FullName, destination);
        }
    }

    private static void CheckWorkingFolder(string working)
    {
        var report = new AppHostStartupReport();
        InstanceConfiguration.CheckWritableDirectory(working, "the uSync folder", report);
        report.ThrowIfBlocked();
    }

    private static StartupFailure InspectionUnavailable(string reason, string remedy) => new(new(reason, remedy), $"{reason} {remedy}");

    private static T Read<T>(string file) where T : class => JsonSerializer.Deserialize<T>(File.ReadAllBytes(file))
        ?? throw new InvalidDataException($"Invalid upgrade record: {file}");

    private static void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temporary = file + ".tmp";
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, value);
            output.Flush(flushToDisk: true);
        }
        File.Move(temporary, file, overwrite: true);
    }
}
