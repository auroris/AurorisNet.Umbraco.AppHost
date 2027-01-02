using UmbracoAppHost.Themes;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Umbraco.Cms.Core.Services;
using uSync.BackOffice.Legacy.Migrators;

namespace UmbracoAppHost.Hosting;

internal sealed record ReleaseApplication(Assembly Assembly);

/// <summary>Test only. ReinstallUpgrade awaits it at named steps; a test throws from it to simulate a crash.</summary>
internal sealed class ReinstallTestHook(Func<string, Task> reached)
{
    internal Task ReachedAsync(string step) => reached(step);
}

internal sealed class ReinstallUpgrade(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<ReinstallUpgrade> logger, ReinstallBaseline baseline)
{
    private string? working;
    private ReinstallFiles.Release? release;
    private byte[]? accounts;
    private HashSet<Guid> preserved = [];
    private string[] failedImports = [];
    private bool verifyFirstImport;
    private bool groupsRestored;
    private bool usersRestored;
    private ReinstallDrafts.Waiting? waiting;
    private volatile bool closed;
    internal bool Closed => closed;
    internal bool InstalledUmbraco { get; private set; }
    /// <summary>A new site, until its first installation has finished. A file in the instance carries this to the next start.</summary>
    internal bool FirstInstallation => installing is not null;
    private volatile string? installing;

    internal async Task PrepareAsync(string instanceRoot, string? hostExport, IEnumerable<ThemeLibrary> themes,
        Action<string> checkWorkingFolder, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var state = Path.Combine(instanceRoot, ".apphost");
        working = Path.Combine(instanceRoot, "uSync");
        var dryRun = configuration.GetValue<bool>("UmbracoAppHost:Upgrade:ReportOnly");
        release = ReinstallFiles.Compose(baseline.Assemblies, hostExport, working,
            themes, folder => ReinstallFiles.Tracker(services, folder),
            services.GetService<ReleaseApplication>()?.Assembly, services.GetRequiredService<AppBlocksDefinitions>());
        var database = services.GetRequiredService<ReinstallDatabase>();
        await using var db = await database.OpenAsync(ct);
        var tables = db is null ? [] : await ReinstallDatabase.TableNamesAsync(db, ct);
        var installed = ReinstallDatabase.HasCms(tables);
        var row = db is null ? null : await ReinstallDatabase.ReadAsync(db, tables, ct);
        accounts = row?.Accounts;
        var unfinished = Path.Combine(state, "installing");
        if (File.Exists(unfinished))
        {
            if (row?.Release is null) installing = unfinished;
            else File.Delete(unfinished);
        }
        var inspection = Path.Combine(state, "upgrade", "inspection.json");
        if (accounts is null && !installed)
        {
            if (row is not null)
                throw InspectionUnavailable("The database records an installed release, but Umbraco's tables are missing.",
                    "Restore the pre-upgrade database backup. To install a new site in this database instead, drop the appHostInstallation table.");
            if (dryRun)
            {
                var error = InspectionUnavailable("There is no installed CMS to inspect.", "Turn off UmbracoAppHost:Upgrade:ReportOnly to install the site.");
                Write(inspection, new { Release = release.Fingerprint, Problems = new[] { error.Message } });
                throw error;
            }
            checkWorkingFolder(working);
            ReinstallFiles.SeedWorkingCopy(release, working);
            Directory.CreateDirectory(state);
            File.WriteAllText(unfinished, "");
            installing = unfinished;
            InstalledUmbraco = true;
            verifyFirstImport = configuration.GetValue("uSync:Settings:ImportOnFirstBoot", true);
            if (verifyFirstImport) services.GetRequiredService<ReinstallImportMonitor>().Begin();
            return;
        }
        if (accounts is null && row?.Release == release.Fingerprint && !dryRun)
        {
            checkWorkingFolder(working);
            return;
        }
        if (accounts is not null && dryRun)
            throw InspectionUnavailable("An upgrade by reinstall is half done.",
                "Turn off UmbracoAppHost:Upgrade:ReportOnly and restart the site to finish it.");

        var problems = new List<string>();
        try { _ = services.GetRequiredService<UmbracoRelationWriter>(); }
        catch (InvalidOperationException error) { problems.Add(error.Message); }
        try { checkWorkingFolder(working); }
        catch (InvalidOperationException error) { problems.Add(error.Message); }
        if (!configuration.GetValue("Umbraco:CMS:Unattended:InstallUnattended", false))
            problems.Add("Umbraco:CMS:Unattended:InstallUnattended must be true.");
        if (!configuration.GetValue("uSync:Settings:ImportOnFirstBoot", true))
            problems.Add("uSync:Settings:ImportOnFirstBoot must be true.");
        if (!string.Equals(configuration["uSync:Settings:FirstBootGroup"] ?? "All", "All", StringComparison.OrdinalIgnoreCase))
            problems.Add("uSync:Settings:FirstBootGroup must be All.");
        foreach (var entry in configuration.AsEnumerable().Where(kv => kv.Key.EndsWith(":FailOnMissingParent", StringComparison.OrdinalIgnoreCase)))
            if ((entry.Key.Equals("uSync:Settings:FailOnMissingParent", StringComparison.OrdinalIgnoreCase)
                || entry.Key.StartsWith("uSync:Sets:Default:HandlerDefaults:", StringComparison.OrdinalIgnoreCase)
                || entry.Key.StartsWith("uSync:Sets:Default:Handlers:", StringComparison.OrdinalIgnoreCase))
                && bool.TryParse(entry.Value, out var enabled) && enabled)
                problems.Add($"{entry.Key} must not be true.");

        void Check(ReinstallFiles.Plan? plan)
        {
            if (plan is not null) problems.AddRange(plan.Problems);
            Write(inspection, new { Release = release.Fingerprint, Problems = problems, Files = plan });
            if (!dryRun && problems.Count != 0)
                throw new ReinstallFailure($"Reinstall inspection found {problems.Count} problems.",
                    "Read .apphost/upgrade/inspection.json. For missing page or media exports, use the previous build to run a full export in Settings → uSync, then retry.",
                    string.Join(Environment.NewLine, problems));
        }

        var backupTaken = configuration[ReinstallServerBackup.Setting];
        var protection = services.GetRequiredService<IDataProtectionProvider>();
        var hook = services.GetService<ReinstallTestHook>();
        if (accounts is not null && problems.Count != 0) Check(null);
        ReinstallFiles.Plan? plan = null;
        try
        {
            if (accounts is null)
            {
                problems.AddRange(await ReinstallDatabase.InspectAsync(db!, tables, ct));
                plan = await ReinstallFiles.InspectAsync(db!, working, release, row?.Manifest, ct);
                if (dryRun && await ReinstallServerBackup.InspectAsync(db!, backupTaken, release.Fingerprint, ct) is { } missing) problems.Add(missing);
            }
            else plan = ReinstallFiles.InspectFolder(working, release, row!.Manifest);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException or System.Data.Common.DbException)
        {
            problems.Add(error.Message);
        }
        Check(plan);
        if (dryRun)
        {
            logger.LogInformation("Upgrade inspection reported {Count} problems. See .apphost/upgrade/inspection.json", problems.Count);
            return;
        }
        if (accounts is null)
        {
            var backupPath = db is Microsoft.Data.Sqlite.SqliteConnection
                ? Path.Combine(state, "database-backups", $"Umbraco-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.sqlite.db")
                : null;
            if (backupPath is not null) ReinstallDatabase.CheckBackupDiskSpace(db!, backupPath);
            accounts = await ReinstallAccounts.CaptureAsync(db!, protection, ct);
            ReinstallAccounts.Read(accounts, protection);
            if (backupPath is not null) ReinstallDatabase.Backup(db!, backupPath);
            else await ReinstallServerBackup.RunAsync(db!, backupTaken, release.Fingerprint, logger, ct);
            ReinstallFiles.Stage(working, release, plan!, services.GetServices<ISyncLegacyMigrator>());
            await ReinstallDatabase.DropAsync(db!, new(null, release.Manifest, accounts, null), hook, ct);
        }
        else
        {
            try { ReinstallAccounts.Read(accounts, protection); }
            catch (Exception error)
            {
                const string description = "The account export in appHostInstallation cannot be read.";
                throw new ReinstallFailure(description, "Restore the pre-upgrade database backup and the matching data/keys folder, then restart the site.", description, error);
            }
            ReinstallFiles.Stage(working, release, plan!, services.GetServices<ISyncLegacyMigrator>());
            if (installed) await ReinstallDatabase.DropAsync(db!, null, hook, ct);
            await ReinstallDatabase.UpdateManifestAsync(db!, release.Manifest, ct);
        }
        preserved = [.. plan!.Preserved];
        var temp = services.GetRequiredService<Umbraco.Cms.Core.Hosting.IHostingEnvironment>().LocalTempPath;
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        InstalledUmbraco = true;
        closed = true;
        services.GetRequiredService<ReinstallImportMonitor>().Begin();
        verifyFirstImport = true;
    }

    internal void VerifyFirstImport(IServiceProvider services)
    {
        if (verifyFirstImport) failedImports = services.GetRequiredService<ReinstallImportMonitor>().Verify(release!.Manifest);
    }

    internal async Task RestoreUsersAsync(IServiceProvider services, CancellationToken ct)
    {
        if (!closed || usersRestored) return;
        try { await ReinstallAccounts.RestoreUsersAsync(services, accounts!, ct); }
        catch (Exception error) { logger.LogCritical(error, "Could not restore backoffice users"); throw; }
        usersRestored = true;
    }

    internal async Task RestoreGroupsAsync(IServiceProvider services, CancellationToken ct)
    {
        if (!closed || groupsRestored) return;
        try { await ReinstallAccounts.RestoreMemberGroupsAsync(services, accounts!, ct); }
        catch (Exception error) { logger.LogCritical(error, "Could not restore member groups"); throw; }
        groupsRestored = true;
    }

    internal async Task FinishAsync(IServiceProvider services, CancellationToken ct)
    {
        if (!InstalledUmbraco || release is null) return;
        ReinstallReport report = new([], [], [], [], failedImports, [], [], [], [], [], [], []);
        if (closed)
        {
            if (!groupsRestored || !usersRestored)
                throw new InvalidOperationException($"Account restore did not finish before the site started (users restored: {usersRestored}, member groups restored: {groupsRestored}). See the first-boot uSync log.");
            report = await ReinstallAccounts.RestoreMembersAndAccessAsync(services, accounts!, release.Manifest, report, ct);
            // A retry needs the saved accounts and the original working exports. Stop before tidying or recording completion.
            if (report.UnprotectedPages.Length != 0)
                throw new InvalidOperationException("Could not restore page protection. Restore the missing pages in the release or uSync export and restart the site."
                    + Environment.NewLine + string.Join(Environment.NewLine, report.UnprotectedPages));
        }
        report = await ReinstallFiles.TidyAsync(services.GetRequiredService<IContentService>(), services.GetRequiredService<IEntityService>(),
            working!, release.Manifest, report, ct, logger);
        if (closed)
        {
            var data = ReinstallAccounts.Read(accounts!, services.GetRequiredService<IDataProtectionProvider>());
            var left = await ReinstallDrafts.RestoreAsync(services, data, preserved, report, logger, ct);
            report = left.Report;
            if (left.Items.Count > 0) waiting = left;
            ReinstallRedirects.Restore(services, data, logger);
        }
        if (waiting is null) Log(report);
        if (verifyFirstImport) await services.GetRequiredService<UmbracoRelationWriter>().RebuildAsync(ct);
        var hook = services.GetService<ReinstallTestHook>();
        if (hook is not null) await hook.ReachedAsync("BeforeRecord");
        await using var scope = services.CreateAsyncScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<ReinstallDatabase>().OpenAsync(ct)
            ?? throw new InvalidOperationException("The installed CMS database could not be opened.");
        await using (var tx = await db.BeginTransactionAsync(ct))
        {
            await ReinstallDatabase.RecordAsync(db, tx, new(release.Fingerprint, release.Manifest, null, closed ? report : null), ct);
            await tx.CommitAsync(ct);
        }
        if (hook is not null) await hook.ReachedAsync("AfterRecord");
        if (installing is { } mark) File.Delete(mark);
        installing = null;
        closed = false;
        accounts = null;
        release = null;
        verifyFirstImport = false;
    }

    /// <summary>
    /// Publishes again what the upgrade could not publish. Umbraco starts the applications after the upgrade has finished, and one of
    /// them may install what a page needs, such as the list of values its form uses. Called once they have all started.
    /// </summary>
    internal async Task PublishWaitingAsync(IServiceProvider services, CancellationToken ct)
    {
        if (waiting is not { } left) return;
        waiting = null;
        var report = left.Report;
        try
        {
            report = (await ReinstallDrafts.RetryAsync(services, left, logger, ct)).Report;
            await using var scope = services.CreateAsyncScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<ReinstallDatabase>().OpenAsync(ct);
            if (db is not null) await ReinstallDatabase.UpdateReportAsync(db, report, ct);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            logger.LogError(error, "Could not publish the pages and Library items that the upgrade left unpublished");
        }
        Log(report);
    }

    private void Log(ReinstallReport report)
    {
        foreach (var (name, entries) in report.Lists())
            foreach (var entry in entries) logger.LogWarning("{Category}: {Entry}", name, entry);
    }

    private static ReinstallFailure InspectionUnavailable(string reason, string remedy) => new(reason, remedy, $"{reason} {remedy}");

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
