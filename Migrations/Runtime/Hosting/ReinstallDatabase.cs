using System.Data.Common;
using System.Text.RegularExpressions;
using AurorisNet.AppBlocks.Connections;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace UmbracoAppHost.Hosting;

/// <summary>The CMS connection prior to boot. An absent managed file is a fresh site, including after an interrupted drop.</summary>
internal sealed class ReinstallDatabase(AppHostInstance instance, IOptionsMonitor<ConnectionStrings> settings, ConnectionCatalog applications)
{
    private static readonly string DropSql = ReadDropScript();
    private static readonly string[] Tables = Regex.Matches(DropSql, @"\(\d+, N'([A-Za-z0-9]+)'\)")
        .Select(match => match.Groups[1].Value).ToArray();
    private static readonly string[] SqliteMigrations = ["20230622183638_InitialCreate", "20230708123456_AddOpenIddict",
        "20240403141051_UpdateOpenIddictToV5", "20251006140958_UpdateOpenIddictToV7"];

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

    internal static Task<List<string>> TableNamesAsync(DbConnection db, CancellationToken ct) => StringsAsync(db, db is SqliteConnection
        ? "SELECT name FROM sqlite_schema WHERE type='table' AND name NOT GLOB 'sqlite_*'"
        : "SELECT name FROM sys.tables WHERE schema_id=SCHEMA_ID()", ct);

    internal static bool HasCms(IEnumerable<string> names) => names.Intersect(Tables, StringComparer.OrdinalIgnoreCase).Any();

    internal static Task<string> IdentityAsync(DbConnection db, CancellationToken ct) =>
        AurorisNet.AppBlocks.Setup.MemberAccountKeyConversion.DatabaseIdentityAsync(db, ct);

    internal async Task<List<string>> InspectAsync(DbConnection db, List<string> names, CancellationToken ct)
    {
        var problems = new List<string>();
        var known = Tables.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var identity = await IdentityAsync(db, ct);
        foreach (var item in applications.List().Where(info => info.Name != ConnectionCatalog.UmbracoConnection))
        {
            using var application = applications.Inspectable(item.Name);
            if (db is SqliteConnection && application is SqliteConnection sqlite)
            {
                var file = new SqliteConnectionStringBuilder(sqlite.ConnectionString);
                if (file.Mode == SqliteOpenMode.Memory || file.DataSource is "" or ":memory:") continue;
                if (file.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                {
                    file.Mode = SqliteOpenMode.ReadOnly;
                    using var read = new SqliteConnection(file.ConnectionString);
                    await read.OpenAsync(ct);
                    if ((await IdentityAsync(read, ct)).Equals(identity, StringComparison.OrdinalIgnoreCase))
                        problems.Add($"Application connection '{item.Name}' uses the CMS database.");
                }
                else if (Path.GetFullPath(file.DataSource).Equals(Path.GetFullPath(db.DataSource), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    problems.Add($"Application connection '{item.Name}' uses the CMS database.");
            }
            else if (db is SqlConnection && application is SqlConnection sql)
            {
                var catalog = new SqlConnectionStringBuilder(sql.ConnectionString).InitialCatalog;
                if (catalog.Length > 0 && !catalog.Equals(db.Database, StringComparison.OrdinalIgnoreCase)) continue;
                if (sql.State != System.Data.ConnectionState.Open) await sql.OpenAsync(ct);
                if ((await IdentityAsync(sql, ct)).Equals(identity, StringComparison.OrdinalIgnoreCase))
                    problems.Add($"Application connection '{item.Name}' uses the CMS database.");
            }
        }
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

    internal void Backup(DbConnection db, string journal)
    {
        if (instance.ManagedSqliteFile is null) return;
        var path = Path.Combine(journal, "Umbraco.sqlite.db");
        using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        backup.Open();
        ((SqliteConnection)db).BackupDatabase(backup);
    }

    internal async Task DropAsync(DbConnection? db, string journal, CancellationToken ct)
    {
        if (instance.ManagedSqliteFile is { } file)
        {
            if (!File.Exists(Path.Combine(journal, "Umbraco.sqlite.db"))) throw new InvalidDataException("The pre-upgrade SQLite backup is missing.");
            if (db is null || await ContainsOnlyCmsAsync(db, ct))
            {
                if (db is not null) await db.CloseAsync();
                using var pooled = new SqliteConnection(settings.CurrentValue.ConnectionString);
                SqliteConnection.ClearPool(pooled);
                foreach (var suffix in new[] { "-wal", "-shm", "-journal", "" }) File.Delete(file + suffix);
                return;
            }
        }
        if (db is null) throw new InvalidOperationException("The configured CMS database could not be opened for recovery.");
        using var command = db.CreateCommand();
        if (db is SqlConnection) { command.CommandText = DropSql; command.CommandTimeout = 0; await command.ExecuteNonQueryAsync(ct); return; }
        var tables = await TableNamesAsync(db, ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        command.Transaction = tx;
        foreach (var table in Tables)
        {
            command.CommandText = $"DROP TABLE IF EXISTS [{table}]";
            await command.ExecuteNonQueryAsync(ct);
        }
        if (tables.Contains("__EFMigrationsHistory"))
        {
            command.CommandText = "DELETE FROM __EFMigrationsHistory WHERE MigrationId IN (" + string.Join(",", SqliteMigrations.Select(m => $"'{m}'")) + ")";
            await command.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    // A managed file can contain application data too. In that case keep the file and
    // use the same table-scoped reset as an explicitly configured SQLite database.
    private static async Task<bool> ContainsOnlyCmsAsync(DbConnection db, CancellationToken ct)
    {
        var names = await TableNamesAsync(db, ct);
        if (names.Except(Tables.Concat(["__EFMigrationsHistory", "__EFMigrationsLock"]), StringComparer.OrdinalIgnoreCase).Any()) return false;
        if ((await StringsAsync(db, "SELECT name FROM sqlite_schema WHERE type IN ('view','trigger')", ct)).Count != 0) return false;
        return !names.Contains("__EFMigrationsHistory") ||
            !(await StringsAsync(db, "SELECT MigrationId FROM __EFMigrationsHistory", ct)).Except(SqliteMigrations).Any();
    }

    private static async Task<List<string>> StringsAsync(DbConnection db, string sql, CancellationToken ct)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        await using var rows = await command.ExecuteReaderAsync(ct);
        var values = new List<string>();
        while (await rows.ReadAsync(ct)) values.Add(rows.GetString(0));
        return values;
    }
}
