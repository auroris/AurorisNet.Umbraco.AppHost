using BreakGlass;
using IdentityServer.Sso;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;

namespace UmbracoAppHost.Tests;

/// <summary>Public contracts of the test fixture and its bundled clients.</summary>
[Collection("Umbraco hosts")]
public sealed class TestingPackageTests
{
    private static readonly string[] TestFrameworks = ["xunit", "nunit", "MSTest", "Microsoft.VisualStudio.TestPlatform", "Microsoft.Testing"];

    [Theory]
    [InlineData(typeof(TestSite))]
    [InlineData(typeof(FormsClient))]
    public void A_testing_package_references_no_test_framework(Type type)
    {
        var frameworks = type.Assembly.GetReferencedAssemblies().Select(reference => reference.Name!)
            .Where(name => TestFrameworks.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.Empty(frameworks);
    }

    [Fact]
    [ResetPublishedContentServices]
    public async Task Account_helpers_honor_programmatic_options_with_the_sign_in_provider_disabled()
    {
        const string memberTypeAlias = "fixtureAccount";
        const string adminName = "fixture-admin@example.invalid";
        const string scheme = "UmbracoMembers.FixtureDirectory";
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            StartSettings = { ["IdentityServer:Enabled"] = "false" },
            ConfigureBuilder = builder =>
            {
                builder.Services.PostConfigure<BreakGlassSettings>(settings => settings.AdminUserName = $" {adminName} ");
                builder.Services.PostConfigure<IdentityServerSettings>(settings => settings.Name = "Fixture / Directory");
                builder.Services.PostConfigure<AccountsSettings>(settings => settings.MemberTypeAlias = memberTypeAlias);
            },
        }, TestContext.Current.CancellationToken);

        Assert.Equal(adminName, site.AdminUserName);
        using var scope = site.CreateScope();
        var services = scope.ServiceProvider;
        Assert.Null(await services.GetRequiredService<IAuthenticationSchemeProvider>().GetSchemeAsync(scheme));
        var types = services.GetRequiredService<IMemberTypeService>();
        var type = new MemberType(services.GetRequiredService<IShortStringHelper>(), Constants.System.Root)
        {
            Alias = memberTypeAlias, Name = "Fixture account",
        };
        Assert.True((await types.CreateAsync(type, Constants.Security.SuperUserKey)).Success);
        Assert.NotEqual(memberTypeAlias, types.GetDefault());

        var member = site.CreateMember("fixture-member", "fixture-member@example.invalid", "Fixture member");
        Assert.Equal(memberTypeAlias, member.ContentTypeAlias);
        site.LinkWindowsIdentity(member.Key, "fixture-sid");
        var login = Assert.Single(services.GetRequiredService<IExternalLoginWithKeyService>().GetExternalLogins(member.Key));
        Assert.Equal(scheme, login.LoginProvider);
        Assert.Equal("fixture-sid", login.ProviderKey);
    }
}
