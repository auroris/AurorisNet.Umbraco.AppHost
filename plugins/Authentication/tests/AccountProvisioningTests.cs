using AurorisNet.AppBlocks.DataSources;
using IdentityServer.Sso;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;

namespace UmbracoAppHost.Authentication.Tests;

[Collection("Authentication host")]
public sealed class AccountProvisioningTests(AuthenticationTestSite fixture)
{
    [Fact]
    public async Task Creating_a_user_grants_a_group_configured_after_installation()
    {
        const string group = "New staff group";
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var members = scope.ServiceProvider.GetRequiredService<IMemberService>();
        var groups = scope.ServiceProvider.GetRequiredService<IMemberGroupService>();
        Assert.Null(await groups.GetByNameAsync(group));

        const string setting = "Accounts:BackOfficeMemberGroups:0";
        var original = site.App.Configuration[setting];
        site.App.Configuration[setting] = group;
        try
        {
            var user = await site.CreateUserAsync("staff-login", "staff@example.invalid", "Staff");
            var member = members.GetByUsername(user.Username);
            Assert.NotNull(member);
            Assert.Contains(group, members.GetAllRoles(member.Id));
            Assert.NotNull(await groups.GetByNameAsync(group));
        }
        finally
        {
            site.App.Configuration[setting] = original;
        }
    }

    [Fact]
    public async Task Creating_an_API_user_leaves_website_members_alone()
    {
        using var scope = fixture.Site.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserService>();
        var members = scope.ServiceProvider.GetRequiredService<IMemberService>();
        var user = await CreateApiUser("service-account", "service@example.invalid");
        Assert.Equal(UserKind.Api, user.Kind);
        Assert.Null(members.GetByUsername(user.Username));
        Assert.Empty(members.GetMembersByEmail(user.Email));

        // A member-only validation failure must not prevent an unrelated API account's creation.
        var disabled = fixture.Site.CreateMember("reserved-service", "former@example.invalid", "Former member");
        disabled.IsApproved = false;
        members.Save(disabled);
        var other = await CreateApiUser(disabled.Username, "another-service@example.invalid");
        Assert.False(members.GetById(disabled.Key)!.IsApproved);
        Assert.Empty(members.GetMembersByEmail(other.Email));

        async Task<IUser> CreateApiUser(string username, string email)
        {
            var result = await users.CreateAsync(Constants.Security.SuperUserKey, new UserCreateModel
            {
                UserName = username,
                Email = email,
                Name = username,
                Kind = UserKind.Api,
                UserGroupKeys = new HashSet<Guid> { Constants.Security.EditorGroupKey },
            }, approveUser: true);
            Assert.True(result.Success, result.Status.ToString());
            return Assert.IsAssignableFrom<IUser>(result.Result.CreatedUser);
        }
    }

    [Fact]
    public async Task Member_links_require_a_matching_provider_and_one_backoffice_user()
    {
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IMemberBackOfficeLink>();
        var provider = Assert.Single(scope.ServiceProvider.GetRequiredService<SsoProviderCatalog>().All);
        var member = site.CreateMember("member-link", "member-link@example.invalid", "Member");
        var first = await site.CreateUserAsync("first-link", "first-link@example.invalid", "First");
        var second = await site.CreateUserAsync("second-link", "second-link@example.invalid", "Second");
        const string externalKey = "sample-directory-id";
        var memberId = member.Key.ToString();
        site.LinkWindowsIdentity(first.Key, externalKey, provider.BackOfficeScheme);
        site.LinkWindowsIdentity(member.Key, externalKey, "UmbracoMembers.Other");
        Assert.Null(await resolver.FindAsync(memberId));
        site.LinkWindowsIdentity(member.Key, externalKey, LegacyWindowsLoginSchemes.Member);
        Assert.Equal(first.Key, (await resolver.FindAsync(memberId))?.Key);
        site.LinkWindowsIdentity(member.Key, "old-id", LegacyWindowsLoginSchemes.Member);
        site.LinkWindowsIdentity(member.Key, externalKey, provider.MemberScheme);
        Assert.Equal(first.Key, (await resolver.FindAsync(memberId))?.Key);

        // A single account may have both its current and its pre-migration link.
        site.LinkWindowsIdentity(first.Key, externalKey, LegacyWindowsLoginSchemes.BackOffice);
        Assert.Equal(first.Key, (await resolver.FindAsync(memberId))?.Key);
        site.LinkWindowsIdentity(first.Key, "new-id", provider.BackOfficeScheme);
        Assert.Equal(first.Key, (await resolver.FindAsync(memberId))?.Key);
        site.LinkWindowsIdentity(first.Key, externalKey, provider.BackOfficeScheme);
        site.LinkWindowsIdentity(first.Key, "old-id", LegacyWindowsLoginSchemes.BackOffice);
        Assert.Equal(first.Key, (await resolver.FindAsync(memberId))?.Key);

        // The same member now has evidence pointing at two distinct backoffice accounts.
        site.LinkWindowsIdentity(first.Key, "different-id", LegacyWindowsLoginSchemes.BackOffice);
        site.LinkWindowsIdentity(second.Key, "old-id", LegacyWindowsLoginSchemes.BackOffice);
        Assert.Null(await resolver.FindAsync(memberId));
    }

    /// <summary>The link is what makes a member a report administrator, so it has to end with either account's standing.</summary>
    [Fact]
    public async Task A_member_link_needs_both_accounts_in_good_standing()
    {
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IMemberBackOfficeLink>();
        var provider = Assert.Single(scope.ServiceProvider.GetRequiredService<SsoProviderCatalog>().All);
        var members = scope.ServiceProvider.GetRequiredService<IMemberService>();
        var users = scope.ServiceProvider.GetRequiredService<IUserService>();
        var member = site.CreateMember("standing-member", "standing-member@example.invalid", "Standing member");
        var user = await site.CreateUserAsync("standing-user", "standing-user@example.invalid", "Standing user");
        const string externalKey = "standing-directory-id";
        site.LinkWindowsIdentity(member.Key, externalKey, provider.MemberScheme);
        site.LinkWindowsIdentity(user.Key, externalKey, provider.BackOfficeScheme);
        Assert.Equal(user.Key, (await resolver.FindAsync(member.Key.ToString()))?.Key);
        // An older session names the member by its number.
        Assert.Equal(user.Key, (await resolver.FindAsync(member.Id.ToString()))?.Key);
        Assert.Null(await resolver.FindAsync("not-an-id"));
        Assert.Null(await resolver.FindAsync(Guid.NewGuid().ToString()));

        foreach (var (close, reopen) in new (Action<IMember>, Action<IMember>)[]
                 {
                     (account => account.IsApproved = false, account => account.IsApproved = true),
                     (account => account.IsLockedOut = true, account => account.IsLockedOut = false),
                 })
        {
            Change(close);
            Assert.Null(await resolver.FindAsync(member.Key.ToString()));
            Change(reopen);
            Assert.Equal(user.Key, (await resolver.FindAsync(member.Key.ToString()))?.Key);
        }

        // The linked user's standing counts as much as the member's, for every caller of the link.
        foreach (var (approved, lockedOut) in new[] { (false, false), (true, true) })
        {
            UserStanding(approved, lockedOut);
            Assert.Null(await resolver.FindAsync(member.Key.ToString()));
            Assert.Null(await resolver.FindAsync(member.Id.ToString()));
            UserStanding(approved: true, lockedOut: false);
            Assert.Equal(user.Key, (await resolver.FindAsync(member.Key.ToString()))?.Key);
        }

        // A retired member keeps its links under a retired username, and stays retired even if someone enables it again.
        var retiredMember = site.CreateMember(AccountRetirement.RetiredUserNamePrefix + "standing", "retired-standing@example.invalid", "Retired member");
        site.LinkWindowsIdentity(retiredMember.Key, "retired-directory-id", provider.MemberScheme);
        var colleague = await site.CreateUserAsync("standing-colleague", "standing-colleague@example.invalid", "Colleague");
        site.LinkWindowsIdentity(colleague.Key, "retired-directory-id", provider.BackOfficeScheme);
        Assert.Null(await resolver.FindAsync(retiredMember.Key.ToString()));

        // An API account is nobody's backoffice identity.
        var apiMember = site.CreateMember("standing-api-member", "standing-api-member@example.invalid", "Api member");
        var api = await users.CreateAsync(Constants.Security.SuperUserKey, new UserCreateModel
        {
            UserName = "standing-api", Email = "standing-api@example.invalid", Name = "Standing api", Kind = UserKind.Api,
            UserGroupKeys = new HashSet<Guid> { Constants.Security.EditorGroupKey },
        }, approveUser: true);
        Assert.True(api.Success, api.Status.ToString());
        site.LinkWindowsIdentity(apiMember.Key, "api-directory-id", provider.MemberScheme);
        site.LinkWindowsIdentity(api.Result.CreatedUser!.Key, "api-directory-id", provider.BackOfficeScheme);
        Assert.Null(await resolver.FindAsync(apiMember.Key.ToString()));

        // Deleting a linked user retires it: the user and its links stay, and the member's link ends.
        Assert.Equal(UserOperationStatus.Success, await users.DeleteAsync(Constants.Security.SuperUserKey, user.Key));
        var retired = await users.GetAsync(user.Key);
        Assert.NotNull(retired);
        Assert.True(AccountRetirement.IsRetired(retired.Username));
        Assert.Contains(scope.ServiceProvider.GetRequiredService<IExternalLoginWithKeyService>().GetExternalLogins(user.Key),
            login => login.LoginProvider == provider.BackOfficeScheme && login.ProviderKey == externalKey);
        Assert.Null(await resolver.FindAsync(member.Key.ToString()));

        void Change(Action<IMember> change)
        {
            var stored = members.GetById(member.Key)!;
            change(stored);
            Assert.True(members.Save(stored, Constants.Security.SuperUserId).Success);
        }

        void UserStanding(bool approved, bool lockedOut)
        {
            var stored = users.GetUserById(user.Id)!;
            stored.IsApproved = approved;
            stored.IsLockedOut = lockedOut;
            users.Save(stored);
            var saved = users.GetUserById(user.Id)!;
            Assert.Equal((approved, lockedOut), (saved.IsApproved, saved.IsLockedOut));
        }
    }

    [Fact]
    public async Task A_members_Windows_SID_counts_only_under_the_member_scheme_and_for_one_member()
    {
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var sids = scope.ServiceProvider.GetRequiredService<IMemberSidResolver>();
        var scheme = scope.ServiceProvider.GetRequiredService<IOptions<IdentityServerSettings>>().Value.MemberScheme;
        var members = scope.ServiceProvider.GetRequiredService<IMemberService>();
        var first = site.CreateMember("sid-first", "sid-first@example.invalid", "Sid first");
        var second = site.CreateMember("sid-second", "sid-second@example.invalid", "Sid second");
        const string sid = "S-1-5-21-100-200-300-4101";

        Assert.Null(sids.WindowsMemberSid(first));
        // A link another provider made says nothing about the member's Windows account.
        site.LinkWindowsIdentity(first.Key, sid, "UmbracoMembers.Other");
        Assert.Null(sids.WindowsMemberSid(first));
        site.LinkWindowsIdentity(first.Key, sid, scheme);
        Assert.Equal(sid, sids.WindowsMemberSid(first));

        // A data source knows the member by its key.
        Assert.Equal(sid, sids.WindowsMemberSid(Account(first.Key.ToString("D"))));
        Assert.Null(sids.WindowsMemberSid(Account(second.Key.ToString("D"))));
        Assert.Null(sids.WindowsMemberSid(Account(Guid.NewGuid().ToString("D"))));
        Assert.Null(sids.WindowsMemberSid(Account(first.Id.ToString())));
        Assert.Null(sids.WindowsMemberSid(DataSourceUser.Anonymous));
        Assert.Null(sids.WindowsMemberSid(Account(first.Key.ToString("D")) with { IsBackOfficeUser = true }));

        // A SID that two members hold identifies neither of them.
        site.LinkWindowsIdentity(second.Key, sid, scheme);
        Assert.Null(sids.WindowsMemberSid(members.GetById(first.Key)!));
        Assert.Null(sids.WindowsMemberSid(members.GetById(second.Key)!));
        Assert.Null(sids.WindowsMemberSid(Account(first.Key.ToString("D"))));

        // Their own SIDs do again.
        site.LinkWindowsIdentity(second.Key, "S-1-5-21-100-200-300-4102", scheme);
        Assert.Equal(sid, sids.WindowsMemberSid(members.GetById(first.Key)!));
        Assert.Equal("S-1-5-21-100-200-300-4102", sids.WindowsMemberSid(members.GetById(second.Key)!));

        static DataSourceUser Account(string key) => new(key, null, "member", null, [], IsBackOfficeUser: false);
    }

    [Fact]
    public async Task A_new_user_cannot_take_over_a_disabled_locked_out_or_retired_member()
    {
        var site = fixture.Site;
        using var scope = site.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<IUserService>();
        var members = scope.ServiceProvider.GetRequiredService<IMemberService>();
        var former = site.CreateMember("former-colleague", "former-colleague@example.invalid", "Former colleague");
        var retired = site.CreateMember(AccountRetirement.RetiredUserNamePrefix + "colleague", "retired-colleague@example.invalid", "Retired colleague");

        foreach (var close in new Action<IMember>[] { account => account.IsApproved = false, account => account.IsLockedOut = true })
        {
            Change(close);
            // The member is found by its username and by its email address alike.
            await Refused(former.Username, "newcomer@example.invalid", former);
            await Refused("newcomer", former.Email, former);
            var direct = Assert.Throws<InvalidOperationException>(() => users.CreateUserWithIdentity("newcomer", former.Email));
            Assert.Contains("disabled, locked out, or retired", direct.Message);
            Assert.Null(users.GetByUsername("newcomer"));
            Change(account => { account.IsApproved = true; account.IsLockedOut = false; });
        }
        await Refused(retired.Username, "retired-newcomer@example.invalid", retired);

        // In good standing again, the member is the new user's member.
        var user = await site.CreateUserAsync(former.Username, "newcomer@example.invalid", "Newcomer");
        Assert.Equal(former.Username, user.Username);
        Assert.Equal(former.Key, members.GetByUsername(former.Username)!.Key);
        Assert.Null(members.GetByEmail("newcomer@example.invalid"));

        async Task Refused(string username, string email, IMember matched)
        {
            var refused = await users.CreateAsync(Constants.Security.SuperUserKey, new UserCreateModel
            {
                UserName = username, Email = email, Name = "Newcomer", UserGroupKeys = new HashSet<Guid> { Constants.Security.EditorGroupKey },
            }, approveUser: true);
            Assert.False(refused.Success);
            Assert.Contains($"Matched member '{matched.Username}' is disabled, locked out, or retired", refused.Result.Error?.ErrorMessage);
            Assert.Null(users.GetByUsername(username));
            Assert.Empty(members.GetAllRoles(matched.Id));
        }

        void Change(Action<IMember> change)
        {
            var stored = members.GetById(former.Key)!;
            change(stored);
            Assert.True(members.Save(stored, Constants.Security.SuperUserId).Success);
        }
    }
}
