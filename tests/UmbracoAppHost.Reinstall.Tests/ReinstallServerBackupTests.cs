using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using UmbracoAppHost.Hosting;
using File = System.IO.File;

namespace UmbracoAppHost.Reinstall.Tests;

public sealed class ReinstallServerBackupTests
{
    private const string Release = "0123456789abcdef0123456789abcdef";

    [Theory]
    [InlineData(null, false)]
    [InlineData("true", false)]
    [InlineData("fedcba987654", false)]
    [InlineData("0123456789AB", true)]
    [InlineData("always", true)]
    public void A_confirmation_names_the_release_it_is_for(string? value, bool confirmed)
        => Assert.Equal(confirmed, ReinstallServerBackup.Confirmed(value, Release));

    [LocalDbFact]
    public async Task A_sql_server_database_is_backed_up_or_the_upgrade_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        const string server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Connect Timeout=90;TrustServerCertificate=true;Pooling=false";
        var database = "apphost_backup_" + Guid.NewGuid().ToString("N");
        using var master = new SqlConnection(server + ";Database=master");
        master.Open();
        Execute(master, $"CREATE DATABASE [{database}]");
        try
        {
            using var db = new SqlConnection(server + ";Database=" + database);
            db.Open();
            Assert.Null(await ReinstallServerBackup.InspectAsync(db, null, Release, ct));
            await ReinstallServerBackup.RunAsync(db, null, Release, NullLogger.Instance, ct);
            using (var command = master.CreateCommand())
            {
                command.CommandText = $"""
                    SELECT f.physical_device_name FROM msdb.dbo.backupset s JOIN msdb.dbo.backupmediafamily f ON f.media_set_id=s.media_set_id
                    WHERE s.database_name=N'{database}' AND s.is_copy_only=1 AND s.type='D'
                    """;
                var file = Assert.IsType<string>(command.ExecuteScalar());
                command.CommandText = $"RESTORE VERIFYONLY FROM DISK=N'{file.Replace("'", "''")}' WITH CHECKSUM";
                command.ExecuteNonQuery();
                File.Delete(file);
            }

            // An account that owns its tables but may not run a backup.
            Execute(db, "CREATE USER site WITHOUT LOGIN; ALTER ROLE db_ddladmin ADD MEMBER site; EXECUTE AS USER='site'");
            Assert.Contains("UmbracoAppHost:Upgrade:BackupTaken to 0123456789ab", await ReinstallServerBackup.InspectAsync(db, null, Release, ct));
            var refused = await Assert.ThrowsAsync<ReinstallFailure>(() => ReinstallServerBackup.RunAsync(db, null, Release, NullLogger.Instance, ct));
            Assert.Contains("0123456789ab", refused.Remedy);
            Assert.Null(await ReinstallServerBackup.InspectAsync(db, "0123456789ab", Release, ct));
            await ReinstallServerBackup.RunAsync(db, "0123456789ab", Release, NullLogger.Instance, ct);
        }
        finally { Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]"); }
    }

    private static void Execute(SqlConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
