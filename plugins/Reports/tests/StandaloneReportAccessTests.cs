using System.Net;
using System.Security.Claims;
using System.Security.Principal;
using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.InteractiveReports.DataSources;
using InteractiveReport.AspNetCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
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

    [Fact]
    public async Task Signed_in_reports_require_a_live_active_account_and_refuse_unprovisioned_windows_principals_and_disabled_cookies()
    {
        const string reportName = "signed-in-orders";
        var ct = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(StandaloneReportAccessTests).Assembly,
            FirstBootGroup = "Settings",
            WaitForAdministratorRename = false,
            Settings = { ["InteractiveReport:SavedReports:Connection"] = ConnectionCatalog.UmbracoConnection },
        }, ct);

        using (var publishScope = site.CreateScope())
        {
            var contents = publishScope.ServiceProvider.GetRequiredService<IContentService>();
            var node = contents.Create(reportName, Constants.System.Root, PublishedReportCatalog.ReportAlias);
            node.SetValue("alias", reportName);
            node.SetValue("connection", ConnectionCatalog.ApplicationConnection);
            node.SetValue("sql", "SELECT 1 AS ORDER_ID");
            Assert.True(contents.Save(node).Success);
#pragma warning disable CS0618
            Assert.True(contents.Publish(node, ["*"]).Success);
#pragma warning restore CS0618
        }

        var member = site.CreateMember("live-member", "live-member@example.invalid", "Live Member");
        var editor = await site.CreateUserAsync("live-editor", "live-editor@example.invalid", "Live Editor");

        static InteractiveReportAuthorizationRequest Request(ClaimsPrincipal principal, InteractiveReportAction action, IServiceProvider services,
            string name = reportName) => new()
        {
            User = principal,
            Action = action,
            RequestServices = services,
            Resource = new() { ReportName = name },
        };
        static ClaimsPrincipal MemberPrincipal(int id) =>
            new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, id.ToString())], IdentityConstants.ApplicationScheme));
        static ClaimsPrincipal BackOfficePrincipal(Guid key) =>
            new(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, key.ToString())], Constants.Security.BackOfficeExposedAuthenticationType));

        using (var activeScope = site.CreateScope())
        {
            var policy = activeScope.ServiceProvider.GetRequiredService<ReportAccessPolicy>();
            foreach (var action in new[] { InteractiveReportAction.ViewReport, InteractiveReportAction.Query, InteractiveReportAction.Export })
            {
                Assert.True(await policy.AuthorizeAsync(Request(MemberPrincipal(member.Id), action, activeScope.ServiceProvider), ct));
                Assert.True(await policy.AuthorizeAsync(Request(BackOfficePrincipal(editor.Key), action, activeScope.ServiceProvider), ct));
            }

            // A name that starts with two underscores is one of the engine's own reports, such as every user's saved views.
            // The same two accounts may not read one, whether the engine has it or not; an administrator may.
            var administrator = await site.CreateUserAsync("live-administrator", "live-administrator@example.invalid", "Live Administrator", Constants.Security.AdminGroupAlias);
            foreach (var reserved in new[] { "__saved-reports", "__anything-else", "__" + reportName })
                foreach (var action in new[] { InteractiveReportAction.ViewReport, InteractiveReportAction.Query, InteractiveReportAction.Export })
                {
                    Assert.False(await policy.AuthorizeAsync(Request(MemberPrincipal(member.Id), action, activeScope.ServiceProvider, reserved), ct));
                    Assert.False(await policy.AuthorizeAsync(Request(BackOfficePrincipal(editor.Key), action, activeScope.ServiceProvider, reserved), ct));
                    Assert.True(await policy.AuthorizeAsync(Request(BackOfficePrincipal(administrator.Key), action, activeScope.ServiceProvider, reserved), ct));
                }
            // One underscore is an ordinary name.
            Assert.True(await policy.AuthorizeAsync(Request(MemberPrincipal(member.Id), InteractiveReportAction.ViewReport, activeScope.ServiceProvider, "_" + reportName), ct));

            ClaimsPrincipal[] windowsPrincipals =
            [
                new(new ClaimsIdentity([new(ClaimTypes.Name, @"DOMAIN\unprovisioned"), new(ClaimTypes.PrimarySid, "S-1-5-21-100-200-300-1001")], "Negotiate")),
                .. (OperatingSystem.IsWindows() ? [new WindowsPrincipal(WindowsIdentity.GetCurrent())] : Array.Empty<ClaimsPrincipal>()),
            ];
            foreach (var windows in windowsPrincipals)
            {
                Assert.True(windows.Identity?.IsAuthenticated);
                foreach (var action in new[] { InteractiveReportAction.ViewReport, InteractiveReportAction.Query, InteractiveReportAction.Export })
                    Assert.False(await policy.AuthorizeAsync(Request(windows, action, activeScope.ServiceProvider), ct));
            }
        }

        // An active member's browser cookie reads the report, then loses access immediately once disabled or locked out.
        using var memberBrowser = await site.SignInMemberAsync(member);
        Assert.Equal(HttpStatusCode.OK, (await memberBrowser.GetAsync($"{site.PathBase}/api/reports/{reportName}/schema", ct)).StatusCode);

        using (var disableScope = site.CreateScope())
        {
            var members = disableScope.ServiceProvider.GetRequiredService<IMemberService>();
            var storedMember = members.GetById(member.Id)!;
            storedMember.IsApproved = false;
            members.Save(storedMember);

            var users = disableScope.ServiceProvider.GetRequiredService<IUserService>();
            editor.IsApproved = false;
            users.Save(editor);
        }

        Assert.False((await memberBrowser.GetAsync($"{site.PathBase}/api/reports/{reportName}/schema", ct)).IsSuccessStatusCode);
        Assert.False((await memberBrowser.GetAsync($"{site.PathBase}/api/reports/{reportName}/default", ct)).IsSuccessStatusCode);

        using (var disabledScope = site.CreateScope())
        {
            var policy = disabledScope.ServiceProvider.GetRequiredService<ReportAccessPolicy>();
            foreach (var action in new[] { InteractiveReportAction.ViewReport, InteractiveReportAction.Query, InteractiveReportAction.Export })
            {
                Assert.False(await policy.AuthorizeAsync(Request(MemberPrincipal(member.Id), action, disabledScope.ServiceProvider), ct));
                Assert.False(await policy.AuthorizeAsync(Request(BackOfficePrincipal(editor.Key), action, disabledScope.ServiceProvider), ct));
            }
        }
    }
}
