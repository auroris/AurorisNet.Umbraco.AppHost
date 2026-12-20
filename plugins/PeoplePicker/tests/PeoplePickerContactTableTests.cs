using System.Data.Common;
using System.Security.Claims;
using AurorisNet.AppBlocks.AccountPickers;
using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.Forms;
using IdentityServer.Directory;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using UmbracoAppHost.PeoplePicker;

namespace UmbracoAppHost.Tests;

/// <summary>Saving a chosen person to the table <c>Directory:SavedPeople</c> names, on a SQLite application database.</summary>
public sealed class PeoplePickerContactTableTests
{
    private static readonly FormExecutionContext Submission = new(new ClaimsPrincipal(), Guid.NewGuid(), Guid.NewGuid(), "1");
    private static PeoplePickerSettings Saving => new() {
        EntireDomain = true, IdentityField = "incumbentSid", NameField = "incumbentName", SavePerson = true,
        ReturnedAttributes = ["displayName", "mail", "extensionAttribute10"],
    };
    private static DirectoryUser Person => new() {
        Sid = "S-1-5-21-1-2-3-1001", Guid = Guid.NewGuid().ToString(), AccountName = "TEST\\person", UserName = "person",
        DisplayName = "Example J@4 WING HQ@CAF", Email = "person@example.invalid", Telephone = "555-0100", Enabled = true,
        Attributes = new Dictionary<string, string> { ["extensionAttribute10"] = " A12 345 678 " },
    };

    private static IConfiguration Settings(params (string Key, string? Value)[] overrides)
    {
        var values = new Dictionary<string, string?> {
            ["Directory:SavedPeople:Connection"] = "SiteDb", ["Directory:SavedPeople:Table"] = "ACTIVE_DIRECTORY",
            ["Directory:SavedPeople:Columns:objectSid"] = "SID", ["Directory:SavedPeople:Columns:displayName"] = "DISPLAY_NAME",
            ["Directory:SavedPeople:Columns:mail"] = "EMAIL", ["Directory:SavedPeople:Columns:extensionAttribute10"] = "SN_PRI",
            ["Directory:SavedPeople:Columns:telephoneNumber"] = "TELEPHONE",
        };
        // A null value leaves the setting out.
        foreach (var (key, value) in overrides) if (value is null) values.Remove(key); else values[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Fact]
    public async Task A_chosen_person_is_inserted_then_updated_leaving_columns_the_picker_does_not_return()
    {
        using var database = new Database();
        var table = database.Table();
        var picker = new PeoplePickerDefinition(Guid.NewGuid(), Guid.NewGuid(), Saving);
        await table.SelectedAsync(Submission, picker, new(Person), TestContext.Current.CancellationToken);
        Assert.Equal(["S-1-5-21-1-2-3-1001", "Example J@4 WING HQ@CAF", "person@example.invalid", "A12 345 678", null], database.Row());

        // Another site wrote the telephone; this picker does not return it, so it stays. An empty mail is written as NULL.
        database.Execute("UPDATE ACTIVE_DIRECTORY SET TELEPHONE = '555-0199'");
        await table.SelectedAsync(Submission, picker, new(Person with { DisplayName = "Renamed J@4 WING HQ@CAF", Email = " " }), TestContext.Current.CancellationToken);
        Assert.Equal(["S-1-5-21-1-2-3-1001", "Renamed J@4 WING HQ@CAF", null, "A12 345 678", "555-0199"], database.Row());
        Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM ACTIVE_DIRECTORY"));

        // A picker with Save the chosen person off writes nothing.
        database.Execute("DELETE FROM ACTIVE_DIRECTORY");
        await table.SelectedAsync(Submission, picker with { Settings = Saving with { SavePerson = false } }, new(Person), TestContext.Current.CancellationToken);
        Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM ACTIVE_DIRECTORY"));
    }

    /// <summary>
    /// SQL Server and Oracle differ from SQLite in how a name is quoted and a parameter is named. SQLite reads both forms,
    /// so it can at least run the statements written for them, against a table named with its schema as a site names it.
    /// </summary>
    [Theory]
    [InlineData(DatabaseDialect.Sqlite)]
    [InlineData(DatabaseDialect.SqlServer)]
    [InlineData(DatabaseDialect.Oracle)]
    public async Task The_statements_for_each_engine_write_to_a_table_named_with_its_schema(DatabaseDialect engine)
    {
        using var database = new Database { Engine = engine };
        var table = database.Table(Settings(("Directory:SavedPeople:Table", "main.ACTIVE_DIRECTORY")));
        var picker = new PeoplePickerDefinition(Guid.NewGuid(), Guid.NewGuid(), Saving);
        await table.SelectedAsync(Submission, picker, new(Person), TestContext.Current.CancellationToken);
        Assert.Equal(["S-1-5-21-1-2-3-1001", "Example J@4 WING HQ@CAF", "person@example.invalid", "A12 345 678", null], database.Row());
        await table.SelectedAsync(Submission, picker, new(Person with { DisplayName = "Renamed" }), TestContext.Current.CancellationToken);
        Assert.Equal(["S-1-5-21-1-2-3-1001", "Renamed", "person@example.invalid", "A12 345 678", null], database.Row());
        Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM ACTIVE_DIRECTORY"));
    }

    [Fact]
    public async Task A_picker_that_returns_no_saved_attribute_records_the_person_once_and_leaves_the_row_alone()
    {
        using var database = new Database();
        var table = database.Table();
        var picker = new PeoplePickerDefinition(Guid.NewGuid(), Guid.NewGuid(), Saving with { ReturnedAttributes = ["department"] });
        await table.SelectedAsync(Submission, picker, new(Person), TestContext.Current.CancellationToken);
        Assert.Equal(["S-1-5-21-1-2-3-1001", null, null, null, null], database.Row());

        // What another picker wrote for the same person stays when this one meets them again.
        database.Execute("UPDATE ACTIVE_DIRECTORY SET DISPLAY_NAME = 'Kept name'");
        await table.SelectedAsync(Submission, picker, new(Person), TestContext.Current.CancellationToken);
        Assert.Equal(["S-1-5-21-1-2-3-1001", "Kept name", null, null, null], database.Row());
        Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM ACTIVE_DIRECTORY"));
    }

    /// <summary>
    /// Two saves can meet a person for the first time together. The other save's row arrives here between this save's
    /// update, which found nobody, and its insert, which then fails on the key.
    /// </summary>
    [Fact]
    public async Task A_person_another_save_recorded_first_is_updated_instead_of_refusing_the_selection()
    {
        using var database = new Database();
        var others = 0;
        database.BeforeInsert = () =>
        {
            others++;
            database.Execute("INSERT INTO ACTIVE_DIRECTORY (SID, DISPLAY_NAME, TELEPHONE) VALUES ('S-1-5-21-1-2-3-1001', 'Written by the other save', '555-0199')");
        };
        var picker = new PeoplePickerDefinition(Guid.NewGuid(), Guid.NewGuid(), Saving);
        await database.Table().SelectedAsync(Submission, picker, new(Person), TestContext.Current.CancellationToken);
        Assert.Equal(1, others);
        // This picker's attributes are written over the other save's; the column it does not return stays.
        Assert.Equal(["S-1-5-21-1-2-3-1001", "Example J@4 WING HQ@CAF", "person@example.invalid", "A12 345 678", "555-0199"], database.Row());
        Assert.Equal(1L, database.Scalar("SELECT COUNT(*) FROM ACTIVE_DIRECTORY"));

        // An insert that fails for a reason of its own leaves no row to update, and the selection is refused.
        database.BeforeInsert = null;
        database.Execute("DELETE FROM ACTIVE_DIRECTORY");
        database.Execute("CREATE TRIGGER NO_NEW_PEOPLE BEFORE INSERT ON ACTIVE_DIRECTORY BEGIN SELECT RAISE(ABORT, 'No new people today'); END");
        var refused = await Assert.ThrowsAsync<AccountPickerException>(() => database.Table().SelectedAsync(Submission, picker, new(Person), TestContext.Current.CancellationToken));
        Assert.Equal(PeoplePickerContactTable.Refusal, refused.Message);
        Assert.True(refused.Unavailable);
        Assert.Equal(0L, database.Scalar("SELECT COUNT(*) FROM ACTIVE_DIRECTORY"));
    }

    [Fact]
    public async Task A_write_that_fails_refuses_the_selection_with_the_message()
    {
        using var database = new Database();
        var table = database.Table(Settings(("Directory:SavedPeople:Table", "MISSING_PEOPLE")));
        var picker = new PeoplePickerDefinition(Guid.NewGuid(), Guid.NewGuid(), Saving);
        var refused = await Assert.ThrowsAsync<AccountPickerException>(() => table.SelectedAsync(Submission, picker, new(Person), TestContext.Current.CancellationToken));
        Assert.Equal(PeoplePickerContactTable.Refusal, refused.Message);
        Assert.True(refused.Unavailable);
    }

    [Fact]
    public void Startup_refuses_settings_that_cannot_be_used_and_publishing_refuses_saving_without_them()
    {
        static string? Problem(params (string Key, string? Value)[] overrides)
            => PeoplePickerSavedPeople.Read(Settings(overrides)).Problem(name => name == "SiteDb");
        Assert.Null(Problem());
        Assert.Null(PeoplePickerSavedPeople.Read(new ConfigurationBuilder().Build()).Problem(_ => false));
        Assert.Contains("together", Problem(("Directory:SavedPeople:Table", "")));
        Assert.Contains("plain names", Problem(("Directory:SavedPeople:Table", "ACTIVE DIRECTORY")));
        Assert.Contains("plain names", Problem(("Directory:SavedPeople:Columns:mail", "EMAIL;--")));
        Assert.Null(Problem(("Directory:SavedPeople:Table", "dbo.ACTIVE_DIRECTORY")));
        Assert.Contains("objectSid", Problem(("Directory:SavedPeople:Columns:objectSid", null)));
        Assert.Contains("more than once", Problem(("Directory:SavedPeople:Columns:mail", "DISPLAY_NAME")));
        Assert.Contains("application database", Problem(("Directory:SavedPeople:Connection", "umbracoDbDSN")));

        string Value(string key) => key == "savePerson" ? "1" : key == "entireDomain" ? "1" : key switch {
            "identityField" => "incumbentSid", "nameField" => "incumbentName", _ => "" };
        Assert.Equal(PeoplePickerBlock.SavingNotSetUp, Assert.Throws<AccountPickerException>(() => new PeoplePickerBlock("", savesPeople: false).ReadSettings(Value)).Message);
        Assert.True(new PeoplePickerBlock("", savesPeople: true).ReadSettings(Value).SavePerson);
    }

    [Theory]
    [InlineData("Example J@4 WING HQ@CAF", "4 WING HQ")]
    [InlineData("Example@1 CAD@CAF", "1 CAD")]
    [InlineData("Plain Name", null)]
    public void The_unit_suggestion_expression_reads_the_unit_from_a_display_name(string name, string? unit)
    {
        using var database = new Database();
        database.Execute($"INSERT INTO ACTIVE_DIRECTORY (SID, DISPLAY_NAME) VALUES ('S-1', '{name}')");
        Assert.Equal(unit, database.Scalar("""
            SELECT trim(substr(p, instr(p, '@') + 1, length(p) - instr(p, '@') - 1))
            FROM (SELECT rtrim(DISPLAY_NAME, replace(DISPLAY_NAME, '@', '')) AS p FROM ACTIVE_DIRECTORY WHERE DISPLAY_NAME LIKE '%@%@%')
            """) as string);
    }

    /// <summary>A SQLite file with the portal's people table, behind an application connection factory.</summary>
    private sealed class Database : IApplicationConnectionFactory, IDisposable
    {
        private readonly string file = Path.Combine(Directory.CreateTempSubdirectory("saved-people-").FullName, "site.db");

        public Database() => Execute("CREATE TABLE ACTIVE_DIRECTORY (SID TEXT PRIMARY KEY, DISPLAY_NAME TEXT, EMAIL TEXT, SN_PRI TEXT, TELEPHONE TEXT)");

        public PeoplePickerContactTable Table(IConfiguration? configuration = null)
            => new(configuration ?? Settings(), this, NullLogger<PeoplePickerContactTable>.Instance);

        /// <summary>Runs just before the table's INSERT, as another save would between this one's two statements.</summary>
        public Action? BeforeInsert { get; set; }

        public DbConnection CreateConnection(string name)
            => name != "SiteDb" ? throw new ConnectionNotRegisteredException(name)
                : BeforeInsert is { } rival ? new Rivalled(ConnectionString, rival) : new SqliteConnection(ConnectionString);

        private string ConnectionString => $"Data Source={file};Pooling=False";
        /// <summary>The engine the statements are written for; the file itself is always SQLite.</summary>
        public DatabaseDialect Engine { get; init; } = DatabaseDialect.Sqlite;

        public DatabaseDialect Dialect(string name) => Engine;
        public void SetDetectedDialect(string name, DatabaseDialect dialect) { }

        public void Execute(string sql)
        {
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public object? Scalar(string sql)
        {
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }

        public string?[] Row()
        {
            using var connection = new SqliteConnection(ConnectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT SID, DISPLAY_NAME, EMAIL, SN_PRI, TELEPHONE FROM ACTIVE_DIRECTORY";
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            return Enumerable.Range(0, 5).Select(i => reader.IsDBNull(i) ? null : reader.GetString(i)).ToArray();
        }

        public void Dispose() => SqliteConnection.ClearAllPools();

        private sealed class Rivalled(string connectionString, Action rival) : SqliteConnection(connectionString)
        {
            public override SqliteCommand CreateCommand() => new BeforeInsertCommand(rival) { Connection = this };
        }

        private sealed class BeforeInsertCommand(Action rival) : SqliteCommand
        {
            public override int ExecuteNonQuery()
            {
                if (CommandText.StartsWith("INSERT", StringComparison.Ordinal)) rival();
                return base.ExecuteNonQuery();
            }
        }
    }
}
