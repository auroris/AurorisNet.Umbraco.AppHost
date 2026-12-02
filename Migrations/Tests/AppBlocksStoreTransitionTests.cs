using AurorisNet.AppBlocks.InteractiveReports.Reports;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class AppBlocksStoreTransitionTests
{
    [Fact]
    public async Task Store_conversions_preserve_application_records_and_commit_once_per_table()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("appblocks-key-stores-");
        try
        {
            var file = Path.Combine(folder.FullName, "application.db");
            var connection = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString();
            await using var site = await TestSite.StartAsync(new TestSiteOptions
            {
                Application = typeof(Program).Assembly,
                Settings = {
                    ["ConnectionStrings:AppBlocksDb"] = connection,
                    ["ConnectionStrings:AppBlocksDb_ProviderName"] = "Microsoft.Data.Sqlite",
                    ["InteractiveReport:SavedReports:Connection"] = "AppBlocksDb",
                    ["InteractiveReport:SavedReports:TablePrefix"] = "SITE_",
                    ["Attachments:Connection"] = "AppBlocksDb",
                }
            }, ct);
            using var scope = site.CreateScope();
            var transition = scope.ServiceProvider.GetRequiredService<AppBlocksMemberTransition>();
            await using var db = new SqliteConnection(connection);
            await db.OpenAsync(ct);
            using var command = db.CreateCommand();
            object? Sql(string sql) { command.CommandText = sql; return command.ExecuteScalar(); }
            Sql("""
                CREATE TABLE SITE_IR_SAVED_REPORTS (OWNER TEXT, TITLE TEXT);
                INSERT INTO SITE_IR_SAVED_REPORTS VALUES ('121','Private view');
                CREATE TABLE SITE_IR_ADMINISTRATORS (IDENTITY_VALUE TEXT PRIMARY KEY);
                INSERT INTO SITE_IR_ADMINISTRATORS VALUES ('210');
                CREATE TABLE APP_ATTACHMENT (ATTACHMENT_ID INTEGER PRIMARY KEY, SIZE INTEGER);
                CREATE TABLE APP_ATTACHMENT_LINK (LINK_ID INTEGER PRIMARY KEY, ATTACHMENT_ID INTEGER, OWNER_ALIAS TEXT);
                INSERT INTO APP_ATTACHMENT VALUES (1,15),(2,22);
                INSERT INTO APP_ATTACHMENT_LINK VALUES (1,1,'pending:requests'),(2,2,'requests');
                """);
            var a = Guid.NewGuid(); var b = Guid.NewGuid();
            var members = new Dictionary<int, Guid> { [121] = a, [210] = b };
            await Assert.ThrowsAsync<InvalidOperationException>(() => transition.ApplyAsync(members, "sqlite/" + file, ct));
            Assert.Equal("121", Sql("SELECT OWNER FROM SITE_IR_SAVED_REPORTS"));
            await transition.ApplyAsync(members, "sqlite/" + Path.Combine(folder.FullName, "cms.db"), ct);
            Assert.Equal(a.ToString("D"), Sql("SELECT OWNER FROM SITE_IR_SAVED_REPORTS WHERE TITLE='Private view'"));
            Assert.Equal(b.ToString("D"), Sql("SELECT IDENTITY_VALUE FROM SITE_IR_ADMINISTRATORS"));
            Assert.Equal(2L, Sql("SELECT ATTACHMENT_ID FROM APP_ATTACHMENT"));
            Assert.Equal(1L, Sql("SELECT COUNT(*) FROM APP_ATTACHMENT_LINK"));
            Sql("INSERT INTO APP_ATTACHMENT VALUES(3,12); INSERT INTO APP_ATTACHMENT_LINK VALUES(3,3,'pending:new');");
            await transition.ApplyAsync(new Dictionary<int, Guid>(), "sqlite/other", ct);
            Assert.Equal(2L, Sql("SELECT COUNT(*) FROM APP_ATTACHMENT_LINK"));
            Assert.Equal(3L, Sql("SELECT COUNT(*) FROM APPBLOCKS_ACCOUNT_KEY_TRANSITION"));
        }
        finally { folder.Delete(recursive: true); }
    }
}
