using System.Security.Claims;
using AurorisNet.AppBlocks.InteractiveReports.Setup;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Reports;

namespace UmbracoAppHost.Tests;

[Collection("Reports sites")]
public sealed class ReportAdministrationTests
{
    /// <summary>
    /// Who administers reports on a running site: Umbraco's Administrators, AppBlocks' own group, this host's configured
    /// groups, and a member through the backoffice user their account links to, which is this host's addition to
    /// AppBlocks' policy. An account's current standing counts, not the ticket.
    /// </summary>
    [Fact]
    public async Task Report_administration_follows_umbraco_appblocks_and_configured_groups_and_a_members_linked_user()
    {
        var link = new TestAccountLink();
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(ReportAdministrationTests).Assembly,
            EnvironmentName = "Production",
            // The accounts are the fixture; no content is needed.
            FirstBootGroup = "Settings",
            WaitForAdministratorRename = false,
            ConfigureBuilder = builder => builder.Services.AddSingleton<IMemberBackOfficeLink>(link),
        }, TestContext.Current.CancellationToken);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        var groups = services.GetRequiredService<IUserGroupService>();
        // Hosts create AppBlocks' recognized group themselves; this host provisions it from configuration.
        var nativeGroup = new UserGroup(services.GetRequiredService<Umbraco.Cms.Core.Strings.IShortStringHelper>())
            { Name = ReportAdministratorGroup.Name, Alias = ReportAdministratorGroup.Alias };
        Assert.True((await groups.CreateAsync(nativeGroup, Constants.Security.SuperUserKey)).Success);
        Assert.NotNull(await groups.GetAsync(ReportAdministratorsGroup.Alias));
        var policy = services.GetRequiredService<ReportAccessPolicy>();

        var linkedMember = site.CreateMember("reports-admin-member", "reports-admin@example.invalid", "Linked member");
        var appBlocksAdministrator = await site.CreateUserAsync("reports-admin", linkedMember.Email, "Reports administrator", ReportAdministratorGroup.Alias);
        var hostAdministrator = await site.CreateUserAsync("host-reports-admin", "host-reports-admin@example.invalid", "Host reports administrator", ReportAdministratorsGroup.Alias);
        var administrator = await site.CreateUserAsync("site-admin", "site-admin@example.invalid", "Site administrator", Constants.Security.AdminGroupAlias);
        var editor = await site.CreateUserAsync("plain-editor", "plain-editor@example.invalid", "Plain editor");
        Assert.True(await policy.IsAdministratorAsync(BackOffice(appBlocksAdministrator)));
        Assert.True(await policy.IsAdministratorAsync(BackOffice(hostAdministrator)));
        Assert.True(await policy.IsAdministratorAsync(BackOffice(administrator)));
        Assert.False(await policy.IsAdministratorAsync(BackOffice(editor)));

        // A member sharing only an email address with an administrator is NOT elevated without an external login link.
        var sameEmailMember = site.CreateMember("same-email-member", appBlocksAdministrator.Email, "Same email member");
        Assert.False(await policy.IsAdministratorAsync(Member(sameEmailMember)));

        // A member administers only when linked through an external login key (SID) to an active administrator backoffice user.
        link.Member = linkedMember;
        link.LinkedUser = () => services.GetRequiredService<IUserService>().GetAsync(appBlocksAdministrator.Key);
        var plainMember = site.CreateMember("plain-member", "plain-member@example.invalid", "Plain member");
        Assert.True(await policy.IsAdministratorAsync(Member(linkedMember)));
        Assert.False(await policy.IsAdministratorAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, linkedMember.Key.ToString())], "Unrelated"))));
        Assert.True(await policy.IsAdministratorAsync(new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, linkedMember.Key.ToString())], IdentityConstants.ApplicationScheme))));
        Assert.False(await policy.IsAdministratorAsync(Member(plainMember)));

        // With both accounts signed in, the backoffice user answers for themselves; otherwise the member's link decides.
        Assert.True(await policy.IsAdministratorAsync(Combined(plainMember, appBlocksAdministrator)));
        Assert.True(await policy.IsAdministratorAsync(Combined(linkedMember, editor)));
        Assert.False(await policy.IsAdministratorAsync(Combined(plainMember, editor)));

        // Standing is read from the store: a disabled account administers nothing, and neither does the member linked to it.
        var users = services.GetRequiredService<IUserService>();
        appBlocksAdministrator.IsApproved = false;
        users.Save(appBlocksAdministrator);
        Assert.False(await policy.IsAdministratorAsync(BackOffice(appBlocksAdministrator)));
        Assert.False(await policy.IsAdministratorAsync(Member(linkedMember)));

        // A locked-out account is in no better standing, for itself or for the member linked to it.
        link.LinkedUser = () => users.GetAsync(hostAdministrator.Key);
        Assert.True(await policy.IsAdministratorAsync(Member(linkedMember)));
        hostAdministrator.IsLockedOut = true;
        users.Save(hostAdministrator);
        Assert.False(await policy.IsAdministratorAsync(BackOffice(hostAdministrator)));
        Assert.False(await policy.IsAdministratorAsync(Member(linkedMember)));
    }

    private sealed class TestAccountLink : IMemberBackOfficeLink
    {
        public IMember? Member { get; set; }
        public Func<Task<IUser?>>? LinkedUser { get; set; }
        public Task<IUser?> FindAsync(string id) => Member is not null && (id == Member.Id.ToString() || id == Member.Key.ToString())
            ? LinkedUser!() : Task.FromResult<IUser?>(null);
    }

    private static ClaimsPrincipal BackOffice(IUser user) => new(new ClaimsIdentity(
        [new(ClaimTypes.NameIdentifier, user.Key.ToString())], Constants.Security.BackOfficeExposedAuthenticationType));

    private static ClaimsPrincipal Member(IMember member) => new(new ClaimsIdentity(
        [new(ClaimTypes.NameIdentifier, member.Id.ToString())], IdentityConstants.ApplicationScheme));

    /// <summary>Both sessions, the member first, as AppBlocks combines them.</summary>
    private static ClaimsPrincipal Combined(IMember member, IUser user)
        => new(Member(member).Identities.Concat(BackOffice(user).Identities));
}
