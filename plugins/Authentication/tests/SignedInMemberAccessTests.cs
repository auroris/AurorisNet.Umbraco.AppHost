using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;

namespace UmbracoAppHost.Authentication.Tests;

public sealed class SignedInMemberAccessTests
{
    [Fact]
    public void Only_an_entry_with_a_signed_in_member_rule_admits_every_member()
    {
        var options = new ProtectedPageAdmissionOptions();
        Assert.True(options.AdmitsSignedInMembers(Entry(SignedInMemberAccess.RuleType)));
        // One such rule is enough beside the page's other rules.
        Assert.True(options.AdmitsSignedInMembers(Entry(Constants.Conventions.PublicAccess.MemberRoleRuleType, SignedInMemberAccess.RuleType)));
        Assert.False(options.AdmitsSignedInMembers(Entry(Constants.Conventions.PublicAccess.MemberRoleRuleType)));
        Assert.False(options.AdmitsSignedInMembers(Entry(Constants.Conventions.PublicAccess.MemberUsernameRuleType)));
        Assert.False(options.AdmitsSignedInMembers(Entry()));
        Assert.False(options.AdmitsSignedInMembers(null));
        // A rule type that differs only in its casing is another rule type.
        Assert.False(options.AdmitsSignedInMembers(Entry(SignedInMemberAccess.RuleType.ToUpperInvariant())));
        Assert.False(options.AdmitsSignedInMembers(Entry((string?)null)));
    }

    [Fact]
    public void A_host_can_register_further_rule_types_beside_the_built_in_one()
    {
        var services = new ServiceCollection();
        services.AddSignedInMemberRuleType("StaffPortal").AddSignedInMemberRuleType("Intranet");
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ProtectedPageAdmissionOptions>>().Value;
        Assert.Equal(new[] { SignedInMemberAccess.RuleType, "Intranet", "StaffPortal" }, options.SignedInMemberRuleTypes.Order(StringComparer.Ordinal).ToArray());
        Assert.True(options.AdmitsSignedInMembers(Entry("Intranet")));
        Assert.False(options.AdmitsSignedInMembers(Entry("intranet")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void A_registered_rule_type_needs_a_name(string ruleType)
        => Assert.Throws<ArgumentException>(() => new ServiceCollection().AddSignedInMemberRuleType(ruleType));

    private static PublicAccessEntry Entry(params string?[] ruleTypes)
        => new(Guid.NewGuid(), 1, 2, 3, ruleTypes.Select(type => new PublicAccessRule { RuleType = type, RuleValue = "members" }));
}
