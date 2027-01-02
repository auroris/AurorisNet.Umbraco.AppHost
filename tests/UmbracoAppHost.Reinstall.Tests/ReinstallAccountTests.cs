using AurorisNet.AppBlocks.Setup;
using UmbracoAppHost.Themes;
using System.Data.Common;
using System.Xml.Linq;
using System.Security.Cryptography;
using BreakGlass;
using IdentityServer.Sso;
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

namespace UmbracoAppHost.Reinstall.Tests;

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

    [Theory]
    [InlineData("BeforeCommit")]
    [InlineData("AfterDrop")]
    [InlineData("BeforeRecord")]
    [InlineData("AfterRecord")]
    public Task Interrupted_sqlite_reinstall_resumes_from_the_database(string step) => RoundTrip(false, crash: step);

    [Fact]
    public Task A_corrected_release_is_staged_after_a_partial_install() => RoundTrip(false, crash: "BeforeRecord", corrected: true);

    [Fact]
    public Task Restoring_the_database_restores_its_release_state() => RoundTrip(false, restoreBackup: true);

    [LocalDbFact]
    public Task A_blocked_sql_server_drop_preserves_the_original_install() => RoundTrip(true, crash: "BeforeCommit");

    private static async Task RoundTrip(bool sqlServer, bool breakGlass = false, string? crash = null, bool corrected = false, bool restoreBackup = false)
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
                : new SqliteConnectionStringBuilder { DataSource = Path.Combine(temp, "accounts.db") }.ToString();
            string? interrupt = null;
            var export = Directory.CreateDirectory(Path.Combine(temp, "export", "Dictionary"));
            var dictionaryKey = Guid.NewGuid();
            void Ship(string text) => new XElement("Dictionary", new XAttribute("Key", dictionaryKey), new XAttribute("Alias", "reinstall-check"),
                new XAttribute("Level", 0), new XElement("Info"), new XElement("Translations", new XElement("Translation", new XAttribute("Language", "en"), text)))
                .Save(Path.Combine(export.FullName, "check.config"));
            Ship("Original");
            var options = new TestSiteOptions {
                Application = typeof(Program).Assembly, Root = temp, UseInstallSnapshot = false,
                InstallTimeout = TimeSpan.FromMinutes(sqlServer ? 8 : 3),
                Settings = {
                    ["ConnectionStrings:umbracoDbDSN"] = restoreBackup ? "" : connection,
                    [USyncFiles.HostExportSetting] = export.Parent!.FullName,
                    ["ConnectionStrings:umbracoDbDSN_ProviderName"] = sqlServer ? "Microsoft.Data.SqlClient" : "Microsoft.Data.Sqlite",
                    ["Accounts:BackOffice:Source"] = "Umbraco", ["Accounts:Members:Source"] = "Umbraco",
                    [BreakGlassSettings.DebugSignInKey] = "false",
                },
                ConfigureBuilder = b => {
                    b.Services.AddSingleton<IDataProtectionProvider>(protection);
                    b.Services.AddSingleton(new ReinstallTestHook(step => step == interrupt ? throw new IOException("Interrupted at " + step) : Task.CompletedTask));
                },
                ConfigureApp = app => app.MapGet("/__tests/account-access/{id:int}", async (int id, IPublicAccessChecker checker) =>
                    (await checker.HasMemberAccessToContentAsync(id)).ToString()),
            };
            Guid memberKey, userKey, groupKey, userGroupKey, externalKey, pageKey;
            int oldUserId, oldGroupId;
            const string password = "Test-member-Only!42", editorPassword = "Test-editor-Only!42", adminPassword = "Test-administrator-Only!42";
            const string recoveryName = "recovery@example.invalid", recoveryPassword = "Test-recovery-Only!42";
            var factor = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            const string group = "Reinstall readers";
            string providerName;
            string state;
            await using (var before = await TestSite.StartAsync(options, ct))
            {
                state = Path.Combine(before.InstanceRoot, ".apphost");
                if (restoreBackup) connection = $"Data Source={Path.Combine(before.InstanceRoot, "data", "Umbraco.sqlite.db")};Pooling=False";
                using var scope = before.CreateScope();
                var services = scope.ServiceProvider;
                var member = before.CreateMember("restore.member", "restore.member@example.invalid", "Restore member", group);
                memberKey = member.Key;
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
                var loginProvider = services.GetRequiredService<SsoProviderCatalog>().BackOffice.First();
                providerName = loginProvider.MemberScheme;
                before.LinkWindowsIdentity(memberKey, "sid-of-test-member", providerName);
                await services.GetRequiredService<ITwoFactorLoginService>().SaveAsync(new TwoFactorLogin {
                    UserOrMemberKey = memberKey, ProviderName = "fixture-two-factor", Secret = factor,
                });
                foreach (var account in new[] { Constants.Security.SuperUserKey, userKey })
                {
                    before.LinkWindowsIdentity(account, $"sid-{account}", loginProvider.BackOfficeScheme);
                    await services.GetRequiredService<ITwoFactorLoginService>().SaveAsync(new TwoFactorLogin {
                        UserOrMemberKey = account, ProviderName = "fixture-two-factor", Secret = factor,
                    });
                }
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
                    HasAccessToInvariantForVariant = true, StartDocumentBlueprintId = Constants.System.Root,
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
            object? Sql(string statement)
            {
                using DbConnection db = sqlServer ? new SqlConnection(connection) : new SqliteConnection(connection);
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = statement;
                return command.ExecuteScalar();
            }
            Sql("INSERT INTO umbracoUserGroup2GranularPermission(userGroupKey,uniqueId,permission,context) " +
                "SELECT userGroupKey,NULL,permission,'fixture' FROM umbracoUserGroup2GranularPermission WHERE uniqueId IS NOT NULL AND LOWER(CAST(userGroupKey AS varchar(36)))='" + userGroupKey + "'");
            var originalRelease = Sql("SELECT release FROM appHostInstallation WHERE id=1");
            Sql("CREATE TABLE applicationCases(id int PRIMARY KEY, title varchar(50))");
            Sql("INSERT INTO applicationCases VALUES(1,'Original case')");
            if (crash is null && !restoreBackup && !breakGlass)
            {
                // A changed release runs preflight; every refusal must leave the recorded release and the accounts intact.
                Ship("Inspect");
                async Task Refuses(string problem)
                {
                    await Assert.ThrowsAsync<StartupFailure>(() => TestSite.StartAsync(options, ct));
                    using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(state, "upgrade", "inspection.json"), ct));
                    Assert.Contains(json.RootElement.GetProperty("Problems").EnumerateArray(), p => p.GetString()!.Contains(problem, StringComparison.OrdinalIgnoreCase));
                    Assert.Equal(originalRelease, Sql("SELECT release FROM appHostInstallation WHERE id=1"));
                    Assert.Equal(DBNull.Value, Sql("SELECT accounts FROM appHostInstallation WHERE id=1"));
                    Assert.Equal(1, Convert.ToInt32(Sql("SELECT COUNT(*) FROM cmsMember WHERE LoginName='restore.member'")));
                }
                Sql("CREATE TABLE outsideReference (userId int REFERENCES umbracoUser(id))");
                await Refuses("references a CMS table");
                Sql("DROP TABLE outsideReference");
                if (sqlServer)
                {
                    Sql("CREATE VIEW dbo.readUsers WITH SCHEMABINDING AS SELECT id FROM dbo.umbracoUser");
                    await Refuses("Schema-bound object [dbo].[readUsers] references a CMS table.");
                    Sql("DROP VIEW dbo.readUsers");
                    var login = "apphost_reader_" + Guid.NewGuid().ToString("N");
                    var loginPassword = "Test!" + Guid.NewGuid().ToString("N");
                    Sql($"CREATE LOGIN [{login}] WITH PASSWORD='{loginPassword}'; CREATE USER [{login}] FOR LOGIN [{login}] WITH DEFAULT_SCHEMA=dbo; ALTER ROLE db_datareader ADD MEMBER [{login}]");
                    try
                    {
                        options.StartSettings["ConnectionStrings:umbracoDbDSN"] = new SqlConnectionStringBuilder(connection) {
                            IntegratedSecurity = false, UserID = login, Password = loginPassword,
                        }.ConnectionString;
                        await Refuses("Missing DROP permission");
                    }
                    finally
                    {
                        options.StartSettings.Remove("ConnectionStrings:umbracoDbDSN");
                        Sql($"DROP USER [{login}]; DROP LOGIN [{login}]");
                    }
                }
                else
                {
                    foreach (var (setting, value) in new[] {
                        ("Umbraco:CMS:Unattended:InstallUnattended", "false"), ("uSync:Settings:ImportOnFirstBoot", "false"),
                        ("uSync:Settings:FirstBootGroup", "Settings"), ("uSync:Settings:FailOnMissingParent", "true"),
                        ("uSync:Sets:Default:HandlerDefaults:FailOnMissingParent", "true"), ("uSync:Sets:Default:Handlers:ContentHandler:FailOnMissingParent", "true")
                    })
                    {
                        options.StartSettings[setting] = value;
                        await Refuses(setting);
                        options.StartSettings.Remove(setting);
                    }
                    var working = Path.Combine(Directory.GetParent(state)!.FullName, "uSync");
                    var saved = working + "-saved";
                    Directory.Move(working, saved);
                    try
                    {
                        File.WriteAllText(working, "Fixture blocks the working folder.");
                        await Refuses("uSync folder");
                    }
                    finally { File.Delete(working); Directory.Move(saved, working); }
                }
                Ship("Original");
            }
            if (crash is null && !restoreBackup) Sql("DROP TABLE appHostInstallation");
            else if (!restoreBackup) Sql("UPDATE appHostInstallation SET release = NULL WHERE id = 1;");
            if (restoreBackup) Ship("Updated");
            if (crash is not null)
            {
                if (sqlServer)
                    Sql("CREATE TRIGGER blockUmbracoDrop ON DATABASE FOR DROP_TABLE AS THROW 50000, 'Drop blocked by test.', 1;");
                else interrupt = crash;
                var failure = await Assert.ThrowsAnyAsync<Exception>(() => TestSite.StartAsync(options, ct));
                interrupt = null;
                if (crash == "BeforeCommit")
                {
                    var refused = Assert.IsType<StartupFailure>(failure);
                    Assert.Equal("AppHost could not drop Umbraco's tables. The database is unchanged.", Assert.Single(refused.Problems).Description);
                    Assert.True(Convert.ToInt32(Sql("SELECT COUNT(*) FROM umbracoUser")) > 1);
                    Assert.Equal(DBNull.Value, Sql("SELECT accounts FROM appHostInstallation WHERE id=1"));
                    if (sqlServer) Sql("DROP TRIGGER blockUmbracoDrop ON DATABASE");
                }
                else
                {
                    Assert.Contains("Interrupted at " + crash, failure.ToString());
                    Assert.Equal(crash == "AfterRecord", Sql("SELECT accounts FROM appHostInstallation WHERE id=1") == DBNull.Value);
                }
                if (crash is "AfterDrop" or "BeforeRecord")
                {
                    options.StartSettings["UmbracoAppHost:Upgrade:ReportOnly"] = "true";
                    var refusal = await Assert.ThrowsAsync<StartupFailure>(() => TestSite.StartAsync(options, ct));
                    Assert.Equal("An upgrade by reinstall is half done.", Assert.Single(refusal.Problems).Description);
                    options.StartSettings.Remove("UmbracoAppHost:Upgrade:ReportOnly");
                }
                if (crash == "AfterDrop")
                {
                    var originalProtection = protection;
                    protection = new EphemeralDataProtectionProvider();
                    var unreadable = await Assert.ThrowsAsync<StartupFailure>(() => TestSite.StartAsync(options, ct));
                    Assert.Equal("The account export in appHostInstallation cannot be read.", Assert.Single(unreadable.Problems).Description);
                    Assert.IsAssignableFrom<CryptographicException>(unreadable.InnerException);
                    protection = originalProtection;
                }
                if (corrected) Ship("Corrected");
            }
            if (restoreBackup)
            {
                await using (await TestSite.StartAsync(options, ct)) { }
                var backup = Assert.Single(Directory.GetFiles(Path.Combine(state, "database-backups"), "*.sqlite.db"));
                using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backup, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
                using (var destination = new SqliteConnection(connection))
                {
                    source.Open();
                    destination.Open();
                    source.BackupDatabase(destination);
                }
                Ship("Original");
                await using (var recovered = await TestSite.StartAsync(options, ct))
                    recovered.CreateMember("recovered.member", "recovered@example.invalid", "Recovered member");
                Ship("Updated");
            }
            if (breakGlass)
            {
                options.StartSettings[BreakGlassSettings.AdminUserNameKey] = recoveryName;
                options.StartSettings[BreakGlassSettings.AdminPasswordKey] = recoveryPassword;
            }
            await using var after = await TestSite.StartAsync(options, ct);
            Assert.Equal("Original case", Sql("SELECT title FROM applicationCases WHERE id=1"));
            var recorded = Sql("SELECT release FROM appHostInstallation WHERE id=1");
            Assert.IsType<string>(recorded);
            if (corrected || restoreBackup) Assert.NotEqual(originalRelease, recorded);
            else Assert.Equal(originalRelease, recorded);
            Assert.Equal(DBNull.Value, Sql("SELECT accounts FROM appHostInstallation WHERE id=1"));
            using var restoredScope = after.CreateScope();
            var restored = restoredScope.ServiceProvider;
            var shipped = ReinstallFiles.Compose(ReferenceFoundation.Libraries, export.Parent!.FullName, after.USyncFolder, restored.GetServices<ThemeLibrary>(),
                folder => ReinstallFiles.Tracker(restored, folder), restored.GetService<ReleaseApplication>()?.Assembly, restored.GetRequiredService<AppBlocksDefinitions>());
            Assert.Equal(shipped.Fingerprint, recorded);
            if (corrected)
                Assert.Equal("Corrected", (await restored.GetRequiredService<IDictionaryItemService>().GetAsync("reinstall-check"))!.Translations.Single(t => t.LanguageIsoCode == "en").Value);
            if (restoreBackup) Assert.NotNull(restored.GetRequiredService<IMemberService>().GetByUsername("recovered.member"));
            var rootPage = restored.GetRequiredService<IContentService>().GetById(pageKey)!;
            Assert.False(rootPage.Trashed);
            Assert.Equal(Constants.System.Root, rootPage.ParentId);
            foreach (var account in new[] { Constants.Security.SuperUserKey, userKey })
            {
                Assert.Contains(restored.GetRequiredService<IExternalLoginWithKeyService>().GetExternalLogins(account), l => l.ProviderKey == $"sid-{account}");
                Assert.Equal(factor, await restored.GetRequiredService<ITwoFactorLoginService>().GetSecretForUserAndProviderAsync(account, "fixture-two-factor"));
            }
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
            Assert.True(editorGroup.HasAccessToInvariantForVariant);
            Assert.Equal(Constants.System.Root, editorGroup.StartDocumentBlueprintId);
            Assert.Contains(editorGroup.GranularPermissions, p => p.Key == pageKey);
            Assert.Equal(1, Convert.ToInt32(Sql("SELECT COUNT(*) FROM umbracoUserGroup2GranularPermission WHERE uniqueId IS NULL AND context='fixture'")));
            Assert.Contains("Umb.Section.Content", editorGroup.AllowedSections);
            var nextGroup = await restored.GetRequiredService<IUserGroupService>().CreateAsync(new UserGroup(restored.GetRequiredService<IShortStringHelper>()) {
                Name = "Next group", Alias = "nextGroup",
            }, Constants.Security.SuperUserKey, []);
            Assert.True(nextGroup.Success && nextGroup.Result!.Id > oldGroupId);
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
