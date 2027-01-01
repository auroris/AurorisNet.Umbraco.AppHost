using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// Backs a SQL Server database up before an upgrade drops the CMS tables. The drop is one transaction, but the import that follows
/// is not, so only a backup brings back a site whose import failed. SQL Server writes the file where it keeps its backups. COPY_ONLY
/// leaves the chain of the site's own scheduled backups as it is.
/// </summary>
internal static class ReinstallServerBackup
{
    internal const string Setting = "UmbracoAppHost:Upgrade:BackupTaken";
    private const string Description = "This upgrade replaces the CMS tables in SQL Server, and AppHost could not back the database up first.";

    /// <summary>Whether the operator said a backup exists: for this release by its identifier, or always, for a database that is backed up elsewhere.</summary>
    internal static bool Confirmed(string? value, string fingerprint)
        => string.Equals(value, "always", StringComparison.OrdinalIgnoreCase) || string.Equals(value, Identifier(fingerprint), StringComparison.OrdinalIgnoreCase);

    internal static string Identifier(string fingerprint) => fingerprint[..Math.Min(12, fingerprint.Length)];

    /// <summary>Why the upgrade would stop, or null when it would not. Backs nothing up.</summary>
    internal static async Task<string?> InspectAsync(DbConnection db, string? setting, string fingerprint, CancellationToken ct)
        => db is not SqlConnection || Confirmed(setting, fingerprint) || await MayBackUpAsync(db, ct) ? null : $"{Description} {Remedy(fingerprint)}";

    internal static async Task RunAsync(DbConnection db, string? setting, string fingerprint, ILogger logger, CancellationToken ct)
    {
        if (db is not SqlConnection || Confirmed(setting, fingerprint)) return;
        if (!await MayBackUpAsync(db, ct))
            throw new ReinstallFailure(Description, Remedy(fingerprint), $"{Description} The site's database account may not run BACKUP DATABASE.");
        var file = $"{db.Database}-before-{Identifier(fingerprint)}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.bak";
        try
        {
            using var command = db.CreateCommand();
            command.CommandTimeout = 0;
            command.CommandText = """
                DECLARE @name sysname = DB_NAME();
                BACKUP DATABASE @name TO DISK=@file WITH COPY_ONLY, CHECKSUM, NAME=N'Before an AppHost upgrade';
                """;
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@file";
            parameter.Value = file;
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException error)
        {
            throw new ReinstallFailure(Description, Remedy(fingerprint), $"{Description} {error.Message}", error);
        }
        logger.LogWarning("SQL Server backed up {Database} as {File} in its backup folder before the upgrade. The file holds password hashes and "
            + "two-factor secrets. Delete it once the upgrade is verified.", db.Database, file);
    }

    private static string Remedy(string fingerprint) =>
        $"Back up the database, then set {Setting} to {Identifier(fingerprint)} in instance.json and restart the site. "
        + "Or give the site's database account the db_backupoperator role, and AppHost makes the backup.";

    private static async Task<bool> MayBackUpAsync(DbConnection db, CancellationToken ct)
    {
        using var command = db.CreateCommand();
        // Azure SQL Database and Managed Instance keep their own backups and refuse BACKUP to a file.
        command.CommandText = "SELECT CASE WHEN CAST(SERVERPROPERTY('EngineEdition') AS int) IN (5,8) THEN 0 ELSE COALESCE(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','BACKUP DATABASE'),0) END";
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct)) == 1;
    }
}
