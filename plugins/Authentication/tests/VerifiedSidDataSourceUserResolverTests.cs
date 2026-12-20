using System.Security.Claims;
using AurorisNet.AppBlocks.DataSources;
using AurorisNet.AppBlocks.Forms;
using Umbraco.Cms.Core.Models;

namespace UmbracoAppHost.Authentication.Tests;

/// <summary>What data sources and the people picker are told a member's SID is, on top of what AppBlocks resolved.</summary>
public sealed class VerifiedSidDataSourceUserResolverTests
{
    private const string Verified = "S-1-5-21-100-200-300-4201";
    private static readonly FormExecutionContext Submission = new(new ClaimsPrincipal(), Guid.NewGuid(), Guid.NewGuid(), "1");

    [Fact]
    public async Task A_member_without_a_SID_is_given_the_verified_one_on_both_ways_of_resolving()
    {
        var member = new DataSourceUser(Guid.NewGuid().ToString("D"), null, "member", "member@example.invalid", ["Staff"], IsBackOfficeUser: false);
        var resolver = new VerifiedSidDataSourceUserResolver(new Resolved(member), new Sids(Verified));
        foreach (var user in new[]
                 {
                     await resolver.ResolveAsync(new ClaimsPrincipal(), TestContext.Current.CancellationToken),
                     await resolver.ResolveAsync(Submission, TestContext.Current.CancellationToken),
                 })
        {
            Assert.Equal(member with { Sid = Verified }, user);
            // Nothing else about the account changes.
            Assert.True(user!.IsInMemberGroup("Staff"));
        }
    }

    [Fact]
    public async Task Nobody_else_is_given_a_members_SID()
    {
        var ct = TestContext.Current.CancellationToken;
        var member = new DataSourceUser(Guid.NewGuid().ToString("D"), null, "member", null, [], IsBackOfficeUser: false);
        // No verified SID: the account is answered as it was resolved.
        Assert.Same(member, await new VerifiedSidDataSourceUserResolver(new Resolved(member), new Sids(null)).ResolveAsync(Submission, ct));
        // An account that already carries a SID keeps it.
        var known = member with { Sid = "S-1-5-21-100-200-300-9999" };
        Assert.Same(known, await new VerifiedSidDataSourceUserResolver(new Resolved(known), new Sids(Verified)).ResolveAsync(Submission, ct));
        // A backoffice user alone is no member, and neither is a visitor or nobody at all.
        var editor = new DataSourceUser("backoffice:" + Guid.NewGuid().ToString("D"), null, "editor", null, [], IsBackOfficeUser: true);
        Assert.Same(editor, await new VerifiedSidDataSourceUserResolver(new Resolved(editor), new Sids(Verified)).ResolveAsync(Submission, ct));
        Assert.Same(DataSourceUser.Anonymous, await new VerifiedSidDataSourceUserResolver(new Resolved(DataSourceUser.Anonymous), new Sids(Verified)).ResolveAsync(Submission, ct));
        Assert.Null(await new VerifiedSidDataSourceUserResolver(new Resolved(null), new Sids(Verified)).ResolveAsync(Submission, ct));
    }

    private sealed class Resolved(DataSourceUser? user) : IDataSourceUserResolver
    {
        public Task<DataSourceUser?> ResolveAsync(ClaimsPrincipal principal, CancellationToken ct) => Task.FromResult(user);
        public Task<DataSourceUser?> ResolveAsync(FormExecutionContext context, CancellationToken ct) => Task.FromResult(user);
    }

    private sealed class Sids(string? sid) : IMemberSidResolver
    {
        public string? WindowsMemberSid(DataSourceUser user) => sid;
        public string? WindowsMemberSid(IMember member) => sid;
    }
}
