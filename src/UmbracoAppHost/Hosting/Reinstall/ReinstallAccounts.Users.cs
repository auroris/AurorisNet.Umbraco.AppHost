using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Cache;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Persistence;
using Umbraco.Cms.Infrastructure.Scoping;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallAccounts
{
    public static Task RestoreUsersAsync(IServiceProvider services, byte[] accounts, CancellationToken ct)
        => RestoreStage(services, accounts, ct, async (provider, db, data) =>
        {
            // A group or user service assigns new numeric IDs. Existing user and group IDs must survive this reinstall.
            var columns = Columns(db);
            var groups = data["Groups"];
            await RestoreWithIdentity(db, "umbracoUserGroup", groups,
                ["contentKey", "mediaKey", "elementKey", "startContentId", "startMediaId", "startElementId"], columns["umbracoUserGroup"], ct);
            var users = data["Users"];
            await RestoreWithIdentity(db, "umbracoUser", users.Where(u => u.Key() != Constants.Security.SuperUserKey), [], columns["umbracoUser"], ct);

            ClearUserCaches(provider);
            var userService = provider.GetRequiredService<IUserService>();
            var admin = await userService.GetAsync(Constants.Security.SuperUserKey)
                ?? throw new InvalidOperationException("The unattended install did not create its built-in administrator.");
            var old = users.Single(u => u.Key() == admin.Key && u.Number("id") == admin.Id);
            admin.Username = old.Text("userLogin");
            admin.Name = old.Text("userName");
            admin.Email = old.Text("userEmail");
            admin.Language = old["userLanguage"];
            admin.Avatar = old["avatar"];
            admin.Kind = (UserKind)old.Number("kind");
            admin.InvitedDate = old.Date("invitedDate");
            admin.CreateDate = old.Date("createDate") ?? admin.CreateDate;
            admin.UpdateDate = old.Date("updateDate") ?? admin.UpdateDate;
            RestoreAuthentication(admin, old, "userPassword", !old.Flag("userDisabled"), old.Flag("userNoConsole"), "failedLoginAttempts");
            userService.Save(admin);
            // UserRepository clears confirmation when the installer login/email changes and may replace a blank
            // password configuration or stamp. The archived account already completed those sign-in operations.
            await db.ExecuteAsync("""
                UPDATE umbracoUser SET emailConfirmedDate=@0, securityStampToken=@1, passwordConfig=@2, updateDate=@3 WHERE id=@4
                """, [Parameter(old, "emailConfirmedDate"), Parameter(old, "securityStampToken"), Parameter(old, "passwordConfig"),
                    Parameter(old, "updateDate"), admin.Id], ct);

            // Replace the fresh defaults too. Removing a default permission or membership at the old site must survive.
            foreach (var group in groups)
            {
                await db.ExecuteAsync("DELETE FROM umbracoUserGroup2App WHERE userGroupId=@0", [group.Number("id")], ct);
                await db.ExecuteAsync("DELETE FROM umbracoUserGroup2Permission WHERE userGroupKey=@0", [group.Key()], ct);
            }
            foreach (var user in users)
                await db.ExecuteAsync("DELETE FROM umbracoUser2UserGroup WHERE userId=@0", [user.Number("id")], ct);
            foreach (var row in data["UserGroups"]) await Insert(db, "umbracoUser2UserGroup", row, columns["umbracoUser2UserGroup"]);
            foreach (var row in data["Sections"]) await Insert(db, "umbracoUserGroup2App", row, columns["umbracoUserGroup2App"]);
            await RestoreUmbraco19Columns(provider, db, data, ct);
            foreach (var row in data["Permissions"]) await Insert(db, "umbracoUserGroup2Permission", row, columns["umbracoUserGroup2Permission"]);
            await RestoreLogins(provider, data, users.Select(u => u.Key()).ToHashSet(), ct);
            provider.GetRequiredService<IKeyValueService>().SetValue("UmbracoAppHost.AdministratorMember", "Complete");
        });

    /// <summary>
    /// The rights that Umbraco 19 added to a user group. The groups of an older site get what Umbraco's own upgrade gives them: the
    /// values that all languages share as the site's setting had it, and the document blueprints with the Settings section, which held them.
    /// </summary>
    private static async Task RestoreUmbraco19Columns(IServiceProvider provider, IUmbracoDatabase db, Archive data, CancellationToken ct)
    {
        foreach (var row in data.Optional(NewInUmbraco19))
            await db.ExecuteAsync("UPDATE umbracoUserGroup SET hasAccessToInvariantForVariant=@0, startDocumentBlueprintId=@1 WHERE id=@2",
                [row.Flag("hasAccessToInvariantForVariant"), row["startDocumentBlueprintId"] == "-1" ? Constants.System.Root : DBNull.Value, row.Number("id")], ct);
        if (data.Tables.ContainsKey(NewInUmbraco19)) return;
#pragma warning disable CS0618 // Umbraco reads the setting only to upgrade.
        var everyGroup = provider.GetRequiredService<IOptions<ContentSettings>>().Value.AllowEditInvariantFromNonDefault;
#pragma warning restore CS0618
        foreach (var group in data["Groups"])
        {
            var id = group.Number("id");
            var sections = data["Sections"].Where(row => row.Number("userGroupId") == id).Select(row => row.Text("app")).ToHashSet();
            var settings = sections.Contains(Constants.Applications.Settings);
            await db.ExecuteAsync("UPDATE umbracoUserGroup SET hasAccessToInvariantForVariant=@0, startDocumentBlueprintId=@1 WHERE id=@2",
                [everyGroup || group.Flag("hasAccessToAllLanguages"), settings ? Constants.System.Root : DBNull.Value, id], ct);
            if (settings && !sections.Contains(Constants.Applications.Library))
                await db.ExecuteAsync("INSERT INTO umbracoUserGroup2App (userGroupId,app) VALUES (@0,@1)", [id, Constants.Applications.Library], ct);
        }
    }

    public static Task RestoreMemberGroupsAsync(IServiceProvider services, byte[] accounts, CancellationToken ct)
        => RestoreStage(services, accounts, ct, async (provider, _, data) =>
        {
            var groups = provider.GetRequiredService<IMemberGroupService>();
            foreach (var row in data["MemberGroups"])
            {
                ct.ThrowIfCancellationRequested();
                var result = await groups.CreateAsync(new MemberGroup {
                    Key = row.Key(), Name = row.Text("name"), CreateDate = row.Date("createDate")!.Value,
                    CreatorId = row["creatorId"] is null ? -1 : row.Number("creatorId"),
                });
                if (!result.Success) throw new InvalidOperationException($"Could not restore member group {row.Key()}: {result.Status}.");
            }
        });

    private static async Task RestoreStage(IServiceProvider services, byte[] accounts, CancellationToken ct,
        Func<IServiceProvider, IUmbracoDatabase, Archive, Task> restore)
    {
        ct.ThrowIfCancellationRequested();
        using var child = services.CreateScope();
        var provider = child.ServiceProvider;
        var archive = Read(accounts, provider.GetRequiredService<IDataProtectionProvider>());
        using (var scope = provider.GetRequiredService<IScopeProvider>().CreateScope())
        {
            await restore(provider, scope.Database, archive);
            scope.Complete();
        }
        ClearUserCaches(provider);
    }

    private static void ClearUserCaches(IServiceProvider provider)
    {
        var caches = provider.GetRequiredService<AppCaches>().IsolatedCaches;
        caches.ClearCache<IUser>();
        caches.ClearCache<IUserGroup>();
    }

    private static void RestoreAuthentication(IMembershipUser target, Row row, string hashColumn, bool approved, bool locked, string failedColumn)
    {
        target.RawPasswordValue = row[hashColumn];
        target.PasswordConfiguration = row["passwordConfig"];
        target.SecurityStamp = row["securityStampToken"];
        target.IsApproved = approved;
        target.IsLockedOut = locked;
        target.FailedPasswordAttempts = row[failedColumn] is null ? 0 : row.Number(failedColumn);
        target.EmailConfirmedDate = row.Date("emailConfirmedDate");
        target.LastLoginDate = row.Date("lastLoginDate");
        target.LastLockoutDate = row.Date("lastLockoutDate");
        target.LastPasswordChangeDate = row.Date("lastPasswordChangeDate");
    }

    private static async Task RestoreLogins(IServiceProvider services, Archive data, HashSet<Guid> accounts, CancellationToken ct)
    {
        var logins = services.GetRequiredService<IExternalLoginWithKeyService>();
        foreach (var group in data["Logins"].GroupBy(l => l.Key("userOrMemberKey")).Where(g => accounts.Contains(g.Key)))
        {
            ct.ThrowIfCancellationRequested();
            logins.Save(group.Key, group.Select(ExternalLoginFrom));
        }
        var factors = services.GetRequiredService<ITwoFactorLoginService>();
        foreach (var row in data["TwoFactor"].Where(f => accounts.Contains(f.Key("userOrMemberKey"))))
        {
            ct.ThrowIfCancellationRequested();
            await factors.SaveAsync(new TwoFactorLogin {
                UserOrMemberKey = row.Key("userOrMemberKey"), ProviderName = row.Text("providerName"), Secret = row.Text("secret"),
            });
        }
    }

    private static IExternalLogin ExternalLoginFrom(Row row)
        => new ExternalLogin(row.Text("loginProvider"), row.Text("providerKey"), row["userData"]);

    private static ILookup<string, string> Columns(IUmbracoDatabase db) => db.SqlContext.SqlSyntax.GetColumnsInSchema(db)
        .ToLookup(c => c.TableName, c => c.ColumnName, StringComparer.OrdinalIgnoreCase);

    private static async Task RestoreWithIdentity(IUmbracoDatabase db, string table, IEnumerable<Row> rows, string[] omit, IEnumerable<string> columns, CancellationToken ct)
    {
        var sqlServer = db.DatabaseType.GetType().Name.Contains("SqlServer", StringComparison.OrdinalIgnoreCase);
        if (sqlServer) await db.ExecuteAsync($"SET IDENTITY_INSERT [{table}] ON");
        try
        {
            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                var fields = row.Keys.Intersect(columns, StringComparer.OrdinalIgnoreCase).Except(omit, StringComparer.OrdinalIgnoreCase).ToArray();
                var current = await db.ExecuteScalarAsync<string?>($"SELECT CAST([key] AS varchar(36)) FROM [{table}] WHERE id=@0", [row.Number("id")], ct);
                if (current is null) await Insert(db, table, row, fields);
                else
                {
                    if (Guid.Parse(current) != row.Key()) throw new InvalidDataException($"Conflicting installed {table} ID {row.Number("id")}.");
                    var update = fields.Where(f => !f.Equals("id", StringComparison.OrdinalIgnoreCase)).ToArray();
                    var assignments = string.Join(", ", update.Select((f, i) => $"{Column(f)}=@{i}"));
                    await db.ExecuteAsync($"UPDATE [{table}] SET {assignments} WHERE id=@{update.Length}",
                        update.Select(f => Parameter(row, f)).Append(row.Number("id")).ToArray(), ct);
                }
            }
        }
        finally { if (sqlServer) await db.ExecuteAsync($"SET IDENTITY_INSERT [{table}] OFF"); }
    }

    private static Task<int> Insert(IUmbracoDatabase db, string table, Row row, IEnumerable<string> available)
    {
        var fields = row.Keys.Intersect(available, StringComparer.OrdinalIgnoreCase).ToArray();
        var columns = string.Join(", ", fields.Select(Column));
        var parameters = string.Join(", ", fields.Select((_, i) => "@" + i));
        return db.ExecuteAsync($"INSERT INTO [{table}] ({columns}) VALUES ({parameters})", fields.Select(f => Parameter(row, f)).ToArray());
    }

    private static object Parameter(Row row, string field)
    {
        if (row[field] is not { } text) return DBNull.Value;
        if (field.EndsWith("Date", StringComparison.OrdinalIgnoreCase)) return row.Date(field)!.Value;
        return field.ToLowerInvariant() switch {
            "key" or "usergroupkey" or "uniqueid" => row.Key(field),
            "id" or "userid" or "usergroupid" or "kind" or "failedloginattempts" => row.Number(field),
            "userdisabled" or "usernoconsole" or "hasaccesstoalllanguages" => row.Flag(field),
            _ => text,
        };
    }

    private static string Column(string name) => "[" + name.Replace("]", "]]") + "]";
}
