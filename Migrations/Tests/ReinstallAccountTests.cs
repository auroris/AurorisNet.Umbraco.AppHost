using System.Security.Cryptography;
using BreakGlass;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using UmbracoAppHost.Hosting;
using uSync.BackOffice;
using uSync.BackOffice.SyncHandlers.Models;
using File = System.IO.File;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
[OwnInstall]
public sealed class ReinstallAccountTests
{
    [Fact]
    public Task Accounts_and_page_access_survive_a_fresh_sqlite_install() => RoundTrip(false);

    [LocalDbFact]
    public Task Accounts_and_page_access_survive_a_fresh_sql_server_install() => RoundTrip(true);

    [Fact]
    public Task Configured_BreakGlass_applies_to_the_restored_administrator() => RoundTrip(false, breakGlass: true);

    private static async Task RoundTrip(bool sqlServer, bool breakGlass = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var temp = Directory.CreateTempSubdirectory("apphost-account-reinstall-").FullName;
        var protection = new EphemeralDataProtectionProvider();
        var database = "apphost_accounts_" + Guid.NewGuid().ToString("N");
        const string server = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;Pooling=false;Connect Timeout=90";
        using var master = new SqlConnection(server + ";Database=master");
        if (sqlServer)
        {
            master.Open();
            await using var create = master.CreateCommand();
            create.CommandText = $"CREATE DATABASE [{database}]";
            await create.ExecuteNonQueryAsync(ct);
        }
        try
        {
            var connection = sqlServer ? server + ";Database=" + database
                : new SqliteConnectionStringBuilder { DataSource = Path.Combine(temp, "accounts.db"), Pooling = false }.ToString();
            var options = new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = temp, UseInstallSnapshot = false,
                Settings = {
                    ["ConnectionStrings:umbracoDbDSN"] = connection,
                    ["ConnectionStrings:umbracoDbDSN_ProviderName"] = sqlServer ? "Microsoft.Data.SqlClient" : "Microsoft.Data.Sqlite",
                    ["Accounts:BackOffice:Source"] = "Umbraco", ["Accounts:Members:Source"] = "Umbraco",
                    [BreakGlassSettings.DebugSignInKey] = "false",
                },
                ConfigureBuilder = b => b.Services.AddSingleton<IDataProtectionProvider>(protection),
                ConfigureApp = app => app.MapGet("/__tests/account-access/{id:int}", async (int id, IPublicAccessChecker checker) =>
                    (await checker.HasMemberAccessToContentAsync(id)).ToString()),
            };
            Guid memberKey, userKey, groupKey, userGroupKey, externalKey, pageKey;
            int oldMemberId, oldUserId, oldGroupId;
            const string password = "Test-member-Only!42", editorPassword = "Test-editor-Only!42", adminPassword = "Test-administrator-Only!42";
            const string recoveryName = "recovery@example.invalid", recoveryPassword = "Test-recovery-Only!42";
            var factor = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            const string group = "Reinstall readers", providerName = "UmbracoMembers.Domain";
            string state;
            await using (var before = await TestSite.StartAsync(options, ct))
            {
                state = Path.Combine(before.InstanceRoot, ".apphost");
                using var scope = before.CreateScope();
                var services = scope.ServiceProvider;
                var member = before.CreateMember("restore.member", "restore.member@example.invalid", "Restore member", group);
                memberKey = member.Key;
                oldMemberId = member.Id;
                member.SetValue("umbracoMemberComments", "Comments restored by alias");
                Assert.True(services.GetRequiredService<IMemberService>().Save(member).Success);
                await before.SetPasswordAsync(member, password);
                before.CreateMember("outside.member", "outside.member@example.invalid", "Outside member");
                var user = await before.CreateUserAsync("restore.editor", "restore.editor@example.invalid", "Restore editor");
                userKey = user.Key;
                oldUserId = user.Id;
                await before.SetPasswordAsync(user, editorPassword);
                var administrator = (await services.GetRequiredService<IUserService>().GetAsync(Constants.Security.SuperUserKey))!;
                administrator.Username = "site.owner";
                administrator.Email = "owner@example.invalid";
                services.GetRequiredService<IUserService>().Save(administrator);
                await before.SetPasswordAsync(administrator, adminPassword);
                before.LinkWindowsIdentity(memberKey, "sid-of-test-member", providerName);
                await services.GetRequiredService<ITwoFactorLoginService>().SaveAsync(new TwoFactorLogin {
                    UserOrMemberKey = memberKey, ProviderName = "fixture-two-factor", Secret = factor,
                });
                groupKey = (await services.GetRequiredService<IMemberGroupService>().GetByNameAsync(group))!.Key;
                var externals = services.GetRequiredService<IExternalMemberService>();
                var external = await externals.CreateAsync(new ExternalMemberIdentity {
                    UserName = "external.fixture", Email = "external@example.invalid", Name = "External fixture", IsApproved = true,
                }, new ExternalLogin(providerName, "sid-of-external-member"));
                Assert.True(external.Success);
                externalKey = external.Result!.Key;
                Assert.True((await externals.AssignRolesAsync(externalKey, [group])).Success);
                var content = services.GetRequiredService<IContentService>();
                var pageType = new ContentType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root) {
                    Alias = "accountFixturePage", Name = "Account fixture page", AllowedAsRoot = true,
                };
                Assert.True((await services.GetRequiredService<IContentTypeService>().CreateAsync(pageType, Constants.Security.SuperUserKey)).Success);
                var target = content.Create("Private page", Constants.System.Root, pageType.Alias);
                Assert.True(content.Save(target).Success);
                Assert.True(content.Publish(target, ["*"]).Success);
                pageKey = target.Key;
                var fallback = content.Create("Please sign in", Constants.System.Root, pageType.Alias);
                Assert.True(content.Save(fallback).Success);
                var access = new PublicAccessEntry(target, fallback, fallback, []);
                access.AddRule(group, Constants.Conventions.PublicAccess.MemberRoleRuleType);
                Assert.True(services.GetRequiredService<IPublicAccessService>().Save(access).Success);
                var userGroups = services.GetRequiredService<IUserGroupService>();
                var permission = (await userGroups.GetAsync(Constants.Security.EditorGroupKey))!.Permissions.First();
                var newGroup = new UserGroup(services.GetRequiredService<IShortStringHelper>()) {
                    Name = "Fixture editors", Alias = "fixtureEditors", StartContentId = target.Id,
                    Permissions = new HashSet<string> { permission },
                    GranularPermissions = new HashSet<IGranularPermission> {
                        new DocumentGranularPermission { Key = target.Key, Permission = permission },
                    },
                };
                newGroup.AddAllowedSection("Umb.Section.Content");
                var created = await userGroups.CreateAsync(newGroup, Constants.Security.SuperUserKey, [userKey]);
                Assert.True(created.Success, created.Status.ToString());
                userGroupKey = created.Result!.Key;
                oldGroupId = created.Result.Id;
                user = (await services.GetRequiredService<IUserService>().GetAsync(userKey))!;
                user.StartContentIds = [target.Id];
                services.GetRequiredService<IUserService>().Save(user);
                var handlers = services.GetRequiredService<ISyncHandlerFactory>()
                    .GetValidHandlers(new SyncHandlerOptions { Action = HandlerActions.Export });
                var actions = await services.GetRequiredService<ISyncService>().ExportAsync(before.USyncFolder, handlers, null);
                Assert.All(actions, action => Assert.True(action.Success, action.Message));
            }
            // The first supported release candidate predates the release marker.
            File.Delete(Path.Combine(state, "installed-release.json"));
            if (breakGlass)
            {
                options.StartSettings[BreakGlassSettings.AdminUserNameKey] = recoveryName;
                options.StartSettings[BreakGlassSettings.AdminPasswordKey] = recoveryPassword;
            }
            await using var after = await TestSite.StartAsync(options, ct);
            var journal = Assert.Single(Directory.EnumerateDirectories(Path.Combine(state, "upgrade")));
            Assert.True(File.Exists(Path.Combine(journal, "completed.json")));
            Assert.Equal(memberKey, ReinstallAccounts.ReadMemberKeys(journal, protection)[oldMemberId]);
            Assert.Throws<CryptographicException>(() => ReinstallAccounts.ReadMemberKeys(journal, new EphemeralDataProtectionProvider()));
            using var restoredScope = after.CreateScope();
            var restored = restoredScope.ServiceProvider;
            var members = restored.GetRequiredService<IMemberManager>();
            var memberIdentity = await members.FindByNameAsync("restore.member");
            Assert.NotNull(memberIdentity);
            Assert.True(await members.CheckPasswordAsync(memberIdentity, password));
            var restoredMember = restored.GetRequiredService<IMemberService>().GetByUsername("restore.member")!;
            Assert.Equal(memberKey, restoredMember.Key);
            Assert.Equal("Comments restored by alias", restoredMember.GetValue<string>("umbracoMemberComments"));
            Assert.Equal(groupKey, (await restored.GetRequiredService<IMemberGroupService>().GetByNameAsync(group))!.Key);
            Assert.Contains(group, restored.GetRequiredService<IMemberService>().GetAllRoles("restore.member"));
            var linked = Assert.Single(restored.GetRequiredService<IExternalLoginWithKeyService>().GetExternalLogins(memberKey));
            Assert.Equal((providerName, "sid-of-test-member"), (linked.LoginProvider, linked.ProviderKey));
            Assert.Equal(factor, await restored.GetRequiredService<ITwoFactorLoginService>().GetSecretForUserAndProviderAsync(memberKey, "fixture-two-factor"));
            var externalMembers = restored.GetRequiredService<IExternalMemberService>();
            Assert.Equal("external.fixture", (await externalMembers.GetByKeyAsync(externalKey))!.UserName);
            Assert.Contains(group, await externalMembers.GetRolesAsync(externalKey));
            var users = restored.GetRequiredService<IBackOfficeUserManager>();
            Assert.True(await users.CheckPasswordAsync((await users.FindByIdAsync(userKey.ToString()))!, editorPassword));
            var restoredAdmin = (await users.FindByIdAsync(Constants.Security.SuperUserKey.ToString()))!;
            var expectedName = breakGlass ? recoveryName : "site.owner";
            var expectedPassword = breakGlass ? recoveryPassword : adminPassword;
            Assert.Equal(expectedName, restoredAdmin.UserName);
            Assert.Equal("owner@example.invalid", restoredAdmin.Email);
            Assert.Equal(-1, (await restored.GetRequiredService<IUserService>().GetAsync(Constants.Security.SuperUserKey))!.Id);
            Assert.True(await users.CheckPasswordAsync(restoredAdmin, expectedPassword));
            Assert.False(await users.CheckPasswordAsync(restoredAdmin, breakGlass ? adminPassword : options.AdminPassword));
            using var signedInAdministrator = await after.SignInBackOfficeAsync(expectedName, expectedPassword);
            var editor = (await restored.GetRequiredService<IUserService>().GetAsync(userKey))!;
            Assert.Equal(oldUserId, editor.Id);
            Assert.Contains(restored.GetRequiredService<IContentService>().GetById(pageKey)!.Id, editor.StartContentIds!);
            Assert.Contains(editor.Groups, group => group.Key == userGroupKey);
            var editorGroup = (await restored.GetRequiredService<IUserGroupService>().GetAsync(userGroupKey))!;
            Assert.Equal(oldGroupId, editorGroup.Id);
            Assert.Equal(restored.GetRequiredService<IContentService>().GetById(pageKey)!.Id, editorGroup.StartContentId);
            Assert.Equal(pageKey, Assert.Single(editorGroup.GranularPermissions).Key);
            Assert.Contains("Umb.Section.Content", editorGroup.AllowedSections);
            var next = await after.CreateUserAsync("next.editor", "next.editor@example.invalid", "Next editor");
            Assert.True(next.Id > oldUserId);
            var rule = Assert.Single((await restored.GetRequiredService<IPublicAccessService>().GetEntryByContentKeyWithoutAncestorsAsync(pageKey)).Result!.Rules);
            Assert.Equal(group, rule.RuleValue);
            var pageId = restored.GetRequiredService<IContentService>().GetById(pageKey)!.Id;
            using var inside = await after.SignInMemberAsync(restoredMember);
            Assert.Equal(nameof(PublicAccessStatus.AccessAccepted), await inside.GetStringAsync($"/__tests/account-access/{pageId}", ct));
            using var outside = await after.SignInMemberAsync(restored.GetRequiredService<IMemberService>().GetByUsername("outside.member")!);
            Assert.Equal(nameof(PublicAccessStatus.AccessDenied), await outside.GetStringAsync($"/__tests/account-access/{pageId}", ct));
        }
        finally
        {
            if (sqlServer)
            {
                await using var cleanup = master.CreateCommand();
                cleanup.CommandText = $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]";
                await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
            }
            SqliteConnection.ClearAllPools();
            // Serilog can still hold the disposable site's log open after the host shuts down.
            try { Directory.Delete(temp, true); }
            catch (IOException) { }
        }
    }
}
