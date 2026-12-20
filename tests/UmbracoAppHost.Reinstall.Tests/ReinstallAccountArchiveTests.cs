using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Umbraco.Cms.Core;
using UmbracoAppHost.Hosting;

namespace UmbracoAppHost.Reinstall.Tests;

/// <summary>
/// The accounts of a site cross an upgrade by reinstall in one protected archive, which is read back before any table
/// is dropped and again, possibly by a later build, when an interrupted upgrade resumes.
/// </summary>
public sealed class ReinstallAccountArchiveTests
{
    private const string Purpose = "UmbracoAppHost.ReinstallAccounts.v1";

    /// <summary>The tables of a version 1 archive, which every build that resumes an upgrade has to find.</summary>
    private static readonly string[] Tables =
    [
        "Users", "Groups", "UserGroups", "Sections", "Permissions", "Granular", "Languages", "Starts", "MemberGroups", "Members",
        "MemberProperties", "Memberships", "ExternalMembers", "ExternalMemberGroups", "Logins", "TwoFactor", "Access", "AccessRules",
    ];

    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    [Fact]
    public void A_complete_archive_with_the_built_in_administrator_is_read_back()
    {
        var archive = ReinstallAccounts.Read(Protect(1, Complete()), Protection);
        Assert.Equal(1, archive.Version);
        Assert.Equal(Tables.Order(), archive.Tables.Keys.Order());
        var administrator = Assert.Single(archive["Users"]);
        Assert.Equal(-1, administrator.Number("id"));
        // A column is found whatever its casing, as the databases differ in what they answer.
        Assert.Equal(Constants.Security.SuperUserKey, administrator.Key("KEY"));
    }

    [Fact]
    public void An_archive_of_another_version_or_without_one_of_its_tables_is_refused()
    {
        var newer = Assert.Throws<InvalidDataException>(() => ReinstallAccounts.Read(Protect(2, Complete()), Protection));
        Assert.Contains("unsupported format", newer.Message);
        foreach (var table in Tables)
        {
            var tables = Complete();
            tables.Remove(table);
            var incomplete = Assert.Throws<InvalidDataException>(() => ReinstallAccounts.Read(Protect(1, tables), Protection));
            Assert.Contains("incomplete", incomplete.Message);
        }
    }

    [Theory]
    [InlineData("5", "1e70a1d6-2f1c-4d6f-b8a4-2c8d5a7f1c11")]
    [InlineData("-1", "1e70a1d6-2f1c-4d6f-b8a4-2c8d5a7f1c11")]
    [InlineData("5", null)]
    public void An_archive_without_the_built_in_administrator_is_refused(string id, string? key)
    {
        var tables = Complete();
        tables["Users"] = [new() { ["id"] = id, ["key"] = key ?? Constants.Security.SuperUserKey.ToString() }];
        var missing = Assert.Throws<InvalidDataException>(() => ReinstallAccounts.Read(Protect(1, tables), Protection));
        Assert.Contains("built-in administrator", missing.Message);
    }

    [Fact]
    public void An_archive_another_sites_keys_protected_is_not_read()
        => Assert.ThrowsAny<CryptographicException>(() => ReinstallAccounts.Read(Protect(1, Complete()), new EphemeralDataProtectionProvider()));

    [Fact]
    public void A_row_reads_flags_numbers_and_dates_as_every_database_writes_them()
    {
        var row = new ReinstallAccounts.Row
        {
            ["one"] = "1", ["capital"] = "True", ["lower"] = "true", ["zero"] = "0", ["no"] = "False", ["count"] = "-12",
            ["utc"] = "2026-03-04T05:06:07.0000000Z", ["unspecified"] = "2026-03-04T05:06:07.0000000", ["never"] = null,
        };
        Assert.True(row.Flag("one"));
        Assert.True(row.Flag("capital"));
        Assert.True(row.Flag("lower"));
        Assert.False(row.Flag("zero"));
        Assert.False(row.Flag("no"));
        Assert.Equal(-12, row.Number("COUNT"));
        var utc = row.Date("utc");
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc), utc);
        Assert.Equal(DateTimeKind.Utc, utc!.Value.Kind);
        Assert.Equal(DateTimeKind.Unspecified, row.Date("unspecified")!.Value.Kind);
        Assert.Null(row.Date("never"));
        // A field the restore needs and the archive holds as null is named, rather than restored as nothing.
        Assert.Contains("never", Assert.Throws<InvalidDataException>(() => row.Text("never")).Message);
        Assert.Contains("never", Assert.Throws<InvalidDataException>(() => row.Flag("never")).Message);
    }

    private static Dictionary<string, List<Dictionary<string, string?>>> Complete()
    {
        var tables = Tables.ToDictionary(table => table, _ => new List<Dictionary<string, string?>>());
        tables["Users"].Add(new() { ["id"] = "-1", ["key"] = Constants.Security.SuperUserKey.ToString() });
        return tables;
    }

    private static byte[] Protect(int version, Dictionary<string, List<Dictionary<string, string?>>> tables)
        => Protection.CreateProtector(Purpose).Protect(JsonSerializer.SerializeToUtf8Bytes(new { Version = version, Tables = tables }));
}
