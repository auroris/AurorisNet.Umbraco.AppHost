using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Persistence.EFCore;
using Umbraco.Cms.Persistence.EFCore.Sqlite;
using Umbraco.Cms.Persistence.EFCore.SqlServer;

namespace UmbracoAppHost.Hosting;

/// <summary>The CMS connection used for reinstall inspection, the transactional drop and the installed release record.</summary>
internal sealed class ReinstallDatabase(IOptionsMonitor<ConnectionStrings> settings)
{
    private static readonly string DropSql = ReadDropScript();
    internal static IReadOnlyList<string> Tables { get; } = Regex.Matches(DropSql, @"\(\d+, N'([A-Za-z0-9]+)'\)")
        .Select(match => match.Groups[1].Value).ToArray();

    internal async Task<DbConnection?> OpenAsync(CancellationToken ct)
    {
        var db = settings.CurrentValue;
        if (!db.IsConnectionStringConfigured()) return null;
        DbConnection connection;
        if (db.ProviderName == Umbraco.Cms.Persistence.Sqlite.Constants.ProviderName)
        {
            var builder = new SqliteConnectionStringBuilder(db.ConnectionString);
            if (builder.Mode == SqliteOpenMode.Memory || builder.DataSource is "" or ":memory:") return null;
            builder.Mode = SqliteOpenMode.ReadWrite;
            builder.Pooling = false;
            connection = new SqliteConnection(builder.ToString());
        }
        else if (db.ProviderName == Umbraco.Cms.Persistence.SqlServer.Constants.ProviderName)
            connection = new SqlConnection(db.ConnectionString);
        else throw new NotSupportedException($"Unsupported CMS provider '{db.ProviderName}'.");
        try { await connection.OpenAsync(ct); return connection; }
        catch (SqliteException error) when (error.SqliteErrorCode == 14 && !File.Exists(((SqliteConnection)connection).DataSource)
            && !((SqliteConnection)connection).DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        { await connection.DisposeAsync(); return null; }
        catch { await connection.DisposeAsync(); throw; }
    }

    private static string ReadDropScript()
    {
        using var resource = typeof(ReinstallDatabase).Assembly.GetManifestResourceStream("UmbracoAppHost.Hosting.SqlServer.drop-umbraco-tables.sql")
            ?? throw new InvalidOperationException("The Umbraco SQL Server drop script is missing.");
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }

    internal static Task<List<string>> TableNamesAsync(DbConnection db, CancellationToken ct, DbTransaction? tx = null) => StringsAsync(db, db is SqliteConnection
        ? "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*'"
        : "SELECT name FROM sys.tables WHERE schema_id=SCHEMA_ID()", ct, tx);

    internal static bool HasCms(IEnumerable<string> names) => names.Intersect(Tables, StringComparer.OrdinalIgnoreCase).Any();

    internal static async Task<List<string>> InspectAsync(DbConnection db, List<string> names, CancellationToken ct)
    {
        var problems = new List<string>();
        var known = Tables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (db is SqliteConnection)
        {
            var others = names.Where(n => !known.Contains(n) && n is not ("__EFMigrationsHistory" or "__EFMigrationsLock")).ToArray();
            foreach (var table in others)
            {
                var quoted = table.Replace("'", "''");
                if ((await StringsAsync(db, $"SELECT [table] FROM pragma_foreign_key_list('{quoted}')", ct)).Any(known.Contains))
                    problems.Add($"Table '{table}' references a CMS table.");
            }
        }
        else
        {
            var list = string.Join(",", Tables.Select(n => $"N'{n}'"));
            problems.AddRange(await StringsAsync(db, $"""
                SELECT CONCAT('Foreign key ',QUOTENAME(f.name),' from ',QUOTENAME(SCHEMA_NAME(p.schema_id)),'.',QUOTENAME(p.name),' references a CMS table.')
                FROM sys.foreign_keys f JOIN sys.tables t ON f.referenced_object_id=t.object_id JOIN sys.tables p ON f.parent_object_id=p.object_id
                WHERE t.schema_id=SCHEMA_ID() AND t.name IN ({list}) AND (p.schema_id<>t.schema_id OR p.name NOT IN ({list}))
                """, ct));
            problems.AddRange(await StringsAsync(db, $"""
                IF COALESCE(HAS_PERMS_BY_NAME('sys.sql_expression_dependencies','OBJECT','SELECT'),0)=0
                    SELECT 'Missing permission to inspect schema-bound objects in the CMS database.'
                ELSE
                    SELECT DISTINCT CONCAT('Schema-bound object ',QUOTENAME(SCHEMA_NAME(o.schema_id)),'.',QUOTENAME(o.name),' references a CMS table.')
                    FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id=d.referencing_id
                    JOIN sys.tables t ON t.object_id=d.referenced_id
                    WHERE d.is_schema_bound_reference=1 AND t.schema_id=SCHEMA_ID() AND t.name IN ({list})
                      AND (o.schema_id<>t.schema_id OR o.name NOT IN ({list}))
                """, ct));
            problems.AddRange(await StringsAsync(db, $"""
                SELECT CONCAT('Missing DROP permission on ',QUOTENAME(t.name)) FROM sys.tables t
                WHERE t.schema_id=SCHEMA_ID() AND t.name IN ({list})
                  AND COALESCE(HAS_PERMS_BY_NAME(SCHEMA_NAME(),'SCHEMA','ALTER'),0)=0
                  AND COALESCE(HAS_PERMS_BY_NAME(QUOTENAME(SCHEMA_NAME())+'.'+QUOTENAME(t.name),'OBJECT','CONTROL'),0)=0
                UNION ALL SELECT 'Missing permission to recreate CMS tables or update EF migration history.'
                WHERE COALESCE(HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','CREATE TABLE'),0)=0
                   OR (OBJECT_ID(QUOTENAME(SCHEMA_NAME())+'.[__EFMigrationsHistory]', 'U') IS NOT NULL
                   AND COALESCE(HAS_PERMS_BY_NAME(QUOTENAME(SCHEMA_NAME())+'.[__EFMigrationsHistory]','OBJECT','DELETE'),0)=0)
                """, ct));
        }
        return problems;
    }

    internal sealed record Installation(string? Release, ReinstallFiles.Manifest? Manifest, byte[]? Accounts, ReinstallReport? Report);

    internal static async Task<Installation?> ReadAsync(DbConnection db, List<string> tables, CancellationToken ct)
    {
        if (!tables.Contains("appHostInstallation", StringComparer.OrdinalIgnoreCase)) return null;
        using var command = db.CreateCommand();
        command.CommandText = "SELECT release,manifest,accounts,report FROM appHostInstallation WHERE id=1";
        await using var row = await command.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        return new(row.IsDBNull(0) ? null : row.GetString(0),
            row.IsDBNull(1) ? null : JsonSerializer.Deserialize<ReinstallFiles.Manifest>(row.GetString(1)),
            row.IsDBNull(2) ? null : (byte[])row.GetValue(2),
            row.IsDBNull(3) ? null : JsonSerializer.Deserialize<ReinstallReport>(row.GetString(3)));
    }

    internal static void CheckBackupDiskSpace(DbConnection db, string backupPath)
    {
        if (db is not SqliteConnection sqlite) return;
        var source = sqlite.DataSource;
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source)) return;
        var size = new FileInfo(source).Length;
        if (File.Exists(source + "-wal")) size += new FileInfo(source + "-wal").Length;
        var required = Math.Max(size * 3, 20L * 1024 * 1024);
        var root = Path.GetPathRoot(Path.GetFullPath(backupPath));
        if (string.IsNullOrWhiteSpace(root)) return;
        try
        {
            var available = new DriveInfo(root).AvailableFreeSpace;
            if (available < required)
            {
                var needMb = Math.Ceiling(required / (1024d * 1024d));
                var freeMb = Math.Floor(available / (1024d * 1024d));
                const string description = "Not enough free disk space to back up the database before upgrading.";
                var remedy = $"Free at least {needMb:0} MB on the instance drive (currently {freeMb:0} MB available), for example by removing old verified backups from .apphost/backups or .apphost/database-backups, then restart the site.";
                throw new ReinstallFailure(description, remedy, $"{description} Required: {needMb:0} MB, available: {freeMb:0} MB.");
            }
        }
        catch (ReinstallFailure) { throw; }
        catch (IOException) { }
        catch (ArgumentException) { }
    }

    internal static void Backup(DbConnection db, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path + ".tmp", Pooling = false }.ToString()))
        {
            backup.Open();
            ((SqliteConnection)db).BackupDatabase(backup);
        }
        File.Move(path + ".tmp", path);
    }

    internal static async Task RecordAsync(DbConnection db, DbTransaction tx, Installation row, CancellationToken ct)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        if (!(await TableNamesAsync(db, ct, tx)).Contains("appHostInstallation", StringComparer.OrdinalIgnoreCase))
        {
            cmd.CommandText = db is SqliteConnection
                ? "CREATE TABLE appHostInstallation (id INTEGER PRIMARY KEY CHECK(id=1), release TEXT NULL, manifest TEXT NULL, accounts BLOB NULL, report TEXT NULL)"
                : "CREATE TABLE appHostInstallation (id int NOT NULL PRIMARY KEY CHECK(id=1), release nvarchar(128) NULL, manifest nvarchar(max) NULL, accounts varbinary(max) NULL, report nvarchar(max) NULL)";
            await cmd.ExecuteNonQueryAsync(ct);
        }
        Add(cmd, "@release", row.Release, System.Data.DbType.String);
        Add(cmd, "@manifest", JsonSerializer.Serialize(row.Manifest), System.Data.DbType.String);
        Add(cmd, "@accounts", row.Accounts, System.Data.DbType.Binary);
        Add(cmd, "@report", row.Report is null ? null : JsonSerializer.Serialize(row.Report), System.Data.DbType.String);
        cmd.CommandText = "SELECT COUNT(*) FROM appHostInstallation WHERE id=1";
        var exists = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) != 0;
        cmd.CommandText = exists
            ? "UPDATE appHostInstallation SET release=@release, manifest=@manifest, accounts=@accounts" + (row.Accounts is null ? ", report=@report" : "") + " WHERE id=1"
            : "INSERT INTO appHostInstallation (id,release,manifest,accounts,report) VALUES (1,@release,@manifest,@accounts,@report)";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void Add(DbCommand cmd, string name, object? value, System.Data.DbType type)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(parameter);
    }

    internal static async Task UpdateManifestAsync(DbConnection db, ReinstallFiles.Manifest manifest, CancellationToken ct)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE appHostInstallation SET manifest=@manifest WHERE id=1";
        Add(cmd, "@manifest", JsonSerializer.Serialize(manifest), System.Data.DbType.String);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static async Task UpdateReportAsync(DbConnection db, ReinstallReport report, CancellationToken ct)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE appHostInstallation SET report=@report WHERE id=1";
        Add(cmd, "@report", JsonSerializer.Serialize(report), System.Data.DbType.String);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    internal static async Task DropAsync(DbConnection db, Installation? export, ReinstallTestHook? hook, CancellationToken ct)
    {
        try
        {
            using var command = db.CreateCommand();
            if (db is SqliteConnection)
            {
                command.CommandText = "PRAGMA foreign_keys=OFF";
                await command.ExecuteNonQueryAsync(ct);
            }
            await using var tx = await db.BeginTransactionAsync(ct);
            command.Transaction = tx;
            if (export is not null) await RecordAsync(db, tx, export, ct);
            if (db is SqlConnection)
            {
                command.CommandText = DropSql;
                command.CommandTimeout = 0;
                await command.ExecuteNonQueryAsync(ct);
            }
            else
            {
                foreach (var table in Tables)
                {
                    command.CommandText = $"DROP TABLE IF EXISTS [{table}]";
                    await command.ExecuteNonQueryAsync(ct);
                }
                command.CommandText = "PRAGMA foreign_key_check";
                await using var rows = await command.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    if (Tables.Contains(rows.GetString(2), StringComparer.OrdinalIgnoreCase))
                        throw new InvalidDataException($"Table '{rows.GetString(0)}' references a CMS table.");
            }
            var tables = await TableNamesAsync(db, ct, tx);
            if (HasCms(tables)) throw new InvalidDataException("Umbraco tables remain after the schema drop.");
            if (tables.Contains("__EFMigrationsHistory", StringComparer.OrdinalIgnoreCase))
            {
                // Use the same migration assembly as Umbraco's installed provider. Other contexts share this table.
                var assembly = db is SqliteConnection ? typeof(SqliteMigrationProviderSetup).Assembly : typeof(SqlServerMigrationProviderSetup).Assembly;
                var migrations = assembly.DefinedTypes
                    .Where(type => !type.IsAbstract && type.IsSubclassOf(typeof(Migration))
                        && type.GetCustomAttribute<DbContextAttribute>()?.ContextType == typeof(UmbracoDbContext))
                    .Select(type => type.GetCustomAttribute<MigrationAttribute>()!.Id).ToArray();
                if (migrations.Length == 0) throw new InvalidDataException("Umbraco's migration assembly contains no migrations.");
                var names = migrations.Select((_, i) => $"@migration{i}").ToArray();
                for (var i = 0; i < names.Length; i++)
                    Add(command, names[i], migrations[i], System.Data.DbType.String);
                command.CommandText = $"DELETE FROM [__EFMigrationsHistory] WHERE [MigrationId] IN ({string.Join(",", names)})";
                await command.ExecuteNonQueryAsync(ct);
            }
            if (hook is not null) await hook.ReachedAsync("BeforeCommit");
            await tx.CommitAsync(ct);
        }
        catch (Exception error)
        {
            const string description = "AppHost could not drop Umbraco's tables. The database is unchanged.";
            var remedy = db is SqlConnection
                ? "Give the site's database account permission to drop and create tables in the CMS database, for example db_ddladmin, then restart the site."
                : "Make the database file and its folder writable by the site's account, close other programs that have it open, then restart the site.";
            throw new ReinstallFailure(description, remedy, description, error);
        }
        if (hook is not null) await hook.ReachedAsync("AfterDrop");
    }

    private static async Task<List<string>> StringsAsync(DbConnection db, string sql, CancellationToken ct, DbTransaction? tx = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        await using var rows = await command.ExecuteReaderAsync(ct);
        var values = new List<string>();
        while (await rows.ReadAsync(ct)) values.Add(rows.GetString(0));
        return values;
    }
}
