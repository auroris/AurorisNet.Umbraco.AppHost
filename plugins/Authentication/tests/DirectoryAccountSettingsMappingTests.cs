using DirectoryAccounts;
using IdentityServer.Sso;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using UmbracoAppHost.Authentication;

namespace UmbracoAppHost.Authentication.Tests;

/// <summary>
/// The Add from directory package reads the <c>Directory</c> section; the host fills it from the
/// identity server, scheme and member type settings its sites already have.
/// </summary>
public sealed class DirectoryAccountSettingsMappingTests
{
    private const string Authority = "https://login.example/IdentityServer";
    private const string Key = "a-test-key-of-24-chars!!";

    [Fact]
    public void The_directory_settings_come_from_IdentityServer_and_Accounts()
    {
        using var services = Services(new()
        {
            ["IdentityServer:Authority"] = Authority,
            ["IdentityServer:DirectoryApiKey"] = Key,
            ["IdentityServer:AcceptAnyServerCertificate"] = "true",
            ["IdentityServer:Name"] = "Corp Login",
            ["Accounts:MemberTypeAlias"] = "staffMember",
        });
        var settings = services.GetRequiredService<IOptions<AccountDirectorySettings>>().Value;

        Assert.Equal(Authority, settings.IdentityServerAuthority);
        Assert.Equal(Key, settings.IdentityServerApiKey);
        Assert.True(settings.IdentityServerAcceptAnyServerCertificate);
        Assert.Equal("Umbraco.CorpLogin", settings.BackOfficeLoginProvider);
        Assert.Equal("UmbracoMembers.CorpLogin", settings.MemberLoginProvider);
        Assert.Equal("staffMember", settings.MemberTypeAlias);
        Assert.Equal(AccountDirectorySource.IdentityServer, AccountDirectorySettings.Choose(settings));
        Assert.IsType<AppHostRetiredAccountPolicy>(services.GetRequiredService<IRetiredAccountPolicy>());
        Assert.IsType<AppHostSignInLinkPolicy>(services.GetRequiredService<ISignInLinkPolicy>());
    }

    [Fact]
    public void The_embedded_identity_server_leaves_the_choice_to_the_domain_and_the_local_accounts_setting()
    {
        using var services = Services(new());
        var settings = services.GetRequiredService<IOptions<AccountDirectorySettings>>().Value;

        Assert.Equal("", settings.IdentityServerAuthority);
        Assert.Equal("Umbraco.IdentityServer", settings.BackOfficeLoginProvider);
        Assert.Equal("Member", settings.MemberTypeAlias);
        Assert.Equal(AccountDirectorySettings.IsOutsideDomain ? AccountDirectorySource.LocalAccounts : AccountDirectorySource.ActiveDirectory,
            AccountDirectorySettings.Choose(settings));
    }

    [Fact]
    public void A_value_in_the_Directory_section_wins()
    {
        using var services = Services(new()
        {
            ["IdentityServer:Authority"] = Authority,
            ["IdentityServer:DirectoryApiKey"] = Key,
            ["IdentityServer:Name"] = "Corp Login",
            ["Accounts:MemberTypeAlias"] = "staffMember",
            ["Directory:IdentityServerAuthority"] = "https://directory.example/IdentityServer",
            ["Directory:IdentityServerApiKey"] = "",
            ["Directory:MemberLoginProvider"] = "UmbracoMembers.Other",
            ["Directory:MemberTypeAlias"] = "contractor",
        });
        var settings = services.GetRequiredService<IOptions<AccountDirectorySettings>>().Value;

        Assert.Equal("https://directory.example/IdentityServer", settings.IdentityServerAuthority);
        Assert.Equal("", settings.IdentityServerApiKey);
        Assert.Equal("Umbraco.CorpLogin", settings.BackOfficeLoginProvider);
        Assert.Equal("UmbracoMembers.Other", settings.MemberLoginProvider);
        Assert.Equal("contractor", settings.MemberTypeAlias);
    }

    [Fact]
    public void Restore_linked_accounts_under_either_policy_and_distinguish_unlinked_accounts()
    {
        var matching = new AppHostRetiredAccountPolicy(Options.Create(new AccountsSettings()));
        var strict = new AppHostRetiredAccountPolicy(Options.Create(new AccountsSettings { LinkByUserNameOnFirstSignIn = false }));
        foreach (var policy in new[] { matching, strict })
        {
            Assert.Contains("groups in Members", policy.RestoreAdvice(DirectoryAccountKind.Member));
            Assert.Contains("groups in Users", policy.RestoreAdvice(DirectoryAccountKind.User));
            Assert.Contains("restore its username and email, then enable it", policy.RestoreAdvice(DirectoryAccountKind.User));
        }
        Assert.Contains("first sign-in", matching.RestoreAdvice(DirectoryAccountKind.Member));
        Assert.Contains("without a link requires separate directory provisioning", strict.RestoreAdvice(DirectoryAccountKind.Member));

        var links = new AppHostSignInLinkPolicy(Options.Create(new AccountsSettings { LinkByUserNameOnFirstSignIn = false }));
        Assert.Equal(new[] { LegacyWindowsLoginSchemes.BackOffice }, links.PreviousLoginProviders(DirectoryAccountKind.User));
        Assert.Equal(new[] { LegacyWindowsLoginSchemes.Member }, links.PreviousLoginProviders(DirectoryAccountKind.Member));
        Assert.False(links.FirstSignInLinksByName);
    }

    [Fact]
    public void Programmatic_directory_settings_and_explicit_host_policies_take_precedence()
    {
        var retirement = new NoRetiredAccounts();
        var links = new DefaultSignInLinkPolicy();
        using var services = Services(new()
        {
            ["IdentityServer:Authority"] = Authority,
            ["IdentityServer:DirectoryApiKey"] = Key,
            ["IdentityServer:AcceptAnyServerCertificate"] = "true",
            ["Accounts:MemberTypeAlias"] = "staffMember",
        }, registrations =>
        {
            registrations.Configure<AccountDirectorySettings>(directory =>
            {
                directory.IdentityServerAuthority = "https://directory.example";
                directory.IdentityServerApiKey = "";
                directory.IdentityServerAcceptAnyServerCertificate = false;
                directory.MemberTypeAlias = "Member";
                directory.MemberLoginProvider = "UmbracoMembers.Custom";
                directory.BackOfficeLoginProvider = "Umbraco.Custom";
            });
            registrations.AddSingleton<IRetiredAccountPolicy>(retirement);
            registrations.AddSingleton<ISignInLinkPolicy>(links);
        });
        var settings = services.GetRequiredService<IOptions<AccountDirectorySettings>>().Value;

        Assert.Equal("https://directory.example", settings.IdentityServerAuthority);
        Assert.Equal("", settings.IdentityServerApiKey);
        Assert.False(settings.IdentityServerAcceptAnyServerCertificate);
        Assert.Equal("Member", settings.MemberTypeAlias);
        Assert.Equal("UmbracoMembers.Custom", settings.MemberLoginProvider);
        Assert.Equal("Umbraco.Custom", settings.BackOfficeLoginProvider);
        Assert.Same(retirement, services.GetRequiredService<IRetiredAccountPolicy>());
        Assert.Same(links, services.GetRequiredService<ISignInLinkPolicy>());
    }

    private static ServiceProvider Services(Dictionary<string, string?> values, Action<IServiceCollection>? configure = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.Configure<IdentityServerSettings>(configuration.GetSection(IdentityServerSettings.SectionName));
        services.Configure<AccountsSettings>(configuration.GetSection(AccountsSettings.SectionName));
        services.Configure<AccountDirectorySettings>(configuration.GetSection(AccountDirectorySettings.SectionName));
        configure?.Invoke(services);
        AuthenticationPlugin.AddDirectoryAccountSettings(services);
        return services.BuildServiceProvider();
    }
}
