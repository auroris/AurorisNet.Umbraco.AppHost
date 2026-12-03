using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using UmbracoAppHost.Reports;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Tests;

[Collection("Reports sites")]
public sealed class StandaloneReportAccessTests
{
    [Fact]
    public async Task Reports_alone_accepts_backoffice_administrators_and_leaves_member_accounts_separate()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(StandaloneReportAccessTests).Assembly,
            FirstBootGroup = "Settings",
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            TestLoginRoute = false,
        }, TestContext.Current.CancellationToken);
        using var scope = site.CreateScope();
        Assert.Null(scope.ServiceProvider.GetService<IMemberBackOfficeLink>());
        var policy = scope.ServiceProvider.GetRequiredService<ReportAccessPolicy>();
        var member = site.CreateMember("reports-member", "reports@example.invalid", "Member");
        var administrator = await site.CreateUserAsync("reports-admin", member.Email, "Administrator", Constants.Security.AdminGroupAlias);
        const string providerKey = "same-external-account";
        site.LinkWindowsIdentity(member.Key, providerKey, Constants.Security.MemberExternalAuthenticationTypePrefix + "Example");
        site.LinkWindowsIdentity(administrator.Key, providerKey, Constants.Security.BackOfficeExternalAuthenticationTypePrefix + "Example");
        static ClaimsPrincipal SignedIn(string scheme, Guid subject) =>
            new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, subject.ToString())], scheme));
        Assert.True(await policy.IsAdministratorAsync(SignedIn(Constants.Security.BackOfficeExposedAuthenticationType, administrator.Key)));
        Assert.False(await policy.IsAdministratorAsync(SignedIn(IdentityConstants.ApplicationScheme, member.Key)));
    }
}
