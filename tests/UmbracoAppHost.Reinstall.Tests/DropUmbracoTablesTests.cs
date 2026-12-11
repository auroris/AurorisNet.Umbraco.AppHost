using UmbracoAppHost.Hosting;
using Microsoft.Data.SqlClient;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Umbraco.Cms.Infrastructure.Migrations.Install;
using Umbraco.Cms.Persistence.EFCore;
using Umbraco.Cms.Persistence.EFCore.Sqlite;

namespace UmbracoAppHost.Reinstall.Tests;

[Collection("Umbraco hosts")]
public sealed class DropUmbracoTablesTests
{
    [Fact]
    public void Drop_list_covers_the_installed_Umbraco_schema_in_dependency_order()
    {
        // Umbraco exposes no public list. Check the reviewed drop list against its own installation DTOs on every bump.
        var field = typeof(DatabaseSchemaCreator).GetField("_orderedTables", BindingFlags.Static | BindingFlags.NonPublic);
        var dtos = Assert.IsAssignableFrom<IEnumerable<Type>>(field?.GetValue(null));
        var cms = dtos.Reverse().Select(type => type.GetCustomAttribute<NPoco.TableNameAttribute>()!.Value);
        var snapshotType = typeof(SqliteMigrationProviderSetup).Assembly.DefinedTypes.Single(type =>
            type.IsSubclassOf(typeof(ModelSnapshot)) && type.GetCustomAttribute<DbContextAttribute>()?.ContextType == typeof(UmbracoDbContext));
        var snapshot = Assert.IsAssignableFrom<ModelSnapshot>(Activator.CreateInstance(snapshotType));
        var efTables = snapshot.Model.GetEntityTypes().Select(type => type.GetTableName()!).ToHashSet();
        Assert.Equal(cms, ReinstallDatabase.Tables.Where(name => !efTables.Contains(name)));
        Assert.Subset(ReinstallDatabase.Tables.ToHashSet(), efTables);
    }

    [LocalDbFact]
    [OwnInstall]
    public async Task Drop_removes_a_fresh_install_in_one_schema_and_can_be_retried()
    {
        const string server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;Connect Timeout=90;TrustServerCertificate=true;Pooling=false";
        using var master = new SqlConnection(server + ";Database=master");
        master.Open();
        var database = "apphost_reinstall_" + Guid.NewGuid().ToString("N");
        Execute(master, $"CREATE DATABASE [{database}]");
        try
        {
            var connectionString = server + ";Database=" + database;
            var options = new TestSiteOptions
            {
                Application = typeof(Program).Assembly,
                UseInstallSnapshot = false,
                InstallTimeout = TimeSpan.FromMinutes(8),
                Settings =
                {
                    ["ConnectionStrings:umbracoDbDSN"] = connectionString,
                    ["ConnectionStrings:umbracoDbDSN_ProviderName"] = "Microsoft.Data.SqlClient",
                },
            };
            // Let the installed Umbraco version supply the schema, including its real dependencies and EF history.
            await using (await TestSite.StartAsync(options, TestContext.Current.CancellationToken)) { }
            using var db = new SqlConnection(connectionString);
            db.Open();
            Task Drop() => ReinstallDatabase.DropAsync(db, null, null, TestContext.Current.CancellationToken);
            var installedTables = Count(db, "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')");
            var installedMigrations = Count(db, "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory");
            Assert.True(installedTables > 1);
            Assert.True(installedMigrations > 0);

            // The instance user's default schema can differ from dbo; an identically named table in dbo must survive.
            Execute(db, "CREATE USER tenant WITHOUT LOGIN WITH DEFAULT_SCHEMA = tenant");
            Execute(db, "CREATE SCHEMA tenant AUTHORIZATION tenant");
            Execute(db, "CREATE TABLE tenant.umbracoUser (id int PRIMARY KEY)");
            Execute(db, "EXECUTE AS USER = 'tenant'");
            await Drop();
            Execute(db, "REVERT");
            Assert.Equal(0, Count(db, "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('tenant')"));

            Execute(db, """
                CREATE TABLE dbo.SiteTable (UserId int CONSTRAINT FK_Site_User REFERENCES dbo.umbracoUser(id));
                INSERT dbo.SiteTable VALUES (-1);
                INSERT dbo.__EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('site_migration', '1.0');
                """);
            // A dependent table outside the drop set makes the entire drop roll back.
            var failure = await Assert.ThrowsAsync<ReinstallFailure>(Drop);
            Assert.IsType<SqlException>(failure.InnerException);
            Assert.Equal(installedTables + 1, Count(db, "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')"));
            Assert.Equal(installedMigrations + 1, Count(db, "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory"));

            Execute(db, "ALTER TABLE dbo.SiteTable DROP CONSTRAINT FK_Site_User");
            await Drop();
            await Drop();
            Assert.Equal(3, Count(db, "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')"));
            Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM dbo.SiteTable WHERE UserId = -1"));
            Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory"));
            Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = 'site_migration'"));

            Execute(db, "DROP TABLE appHostInstallation");
            // The normal unattended installer must be able to rebuild its schema in this same database.
            await using (await TestSite.StartAsync(options, TestContext.Current.CancellationToken)) { }
            Assert.Equal(installedTables + 1, Count(db, "SELECT COUNT(*) FROM sys.tables WHERE schema_id = SCHEMA_ID('dbo')"));
            Assert.Equal(installedMigrations + 1, Count(db, "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory"));
            Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM dbo.SiteTable WHERE UserId = -1"));
            Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId = 'site_migration'"));
        }
        finally
        {
            Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]");
        }
    }

    private static void Execute(SqlConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int Count(SqlConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return (int)command.ExecuteScalar()!;
    }
}
