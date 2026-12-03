using IdentityServer.Sso;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;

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
}
