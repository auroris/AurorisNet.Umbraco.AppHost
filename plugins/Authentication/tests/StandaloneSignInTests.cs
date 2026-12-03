using AurorisNet.AppBlocks.Blocks;
using DirectoryAccounts;
using Microsoft.Extensions.DependencyInjection;
using Umbraco.Cms.Core.Services;
using UmbracoAppHost.Testing;
using UmbracoAppHost.Themes;

[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]

namespace UmbracoAppHost.Authentication.Tests;

public sealed class AuthenticationTestSite : IAsyncLifetime
{
    public TestSite Site { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(StandaloneSignInTests).Assembly,
            FirstBootGroup = "Settings",
            UseInstallSnapshot = false,
            WaitForAdministratorRename = false,
            TestLoginRoute = false,
            Settings =
            {
                ["IdentityServer:Enabled"] = "true",
                ["IdentityServer:Authority"] = "https://identity.example",
                ["IdentityServer:ClientId"] = "authentication-test",
                ["IdentityServer:Name"] = "Corp Login",
            },
        }, TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => Site is null ? ValueTask.CompletedTask : Site.DisposeAsync();
}

[CollectionDefinition("Authentication host")]
public sealed class AuthenticationHostCollection : ICollectionFixture<AuthenticationTestSite>;

[Collection("Authentication host")]
public sealed class StandaloneSignInTests(AuthenticationTestSite fixture)
{
    [Fact]
    public async Task Authentication_alone_creates_its_default_member_group()
    {
        using var scope = fixture.Site.CreateScope();
        var groups = scope.ServiceProvider.GetRequiredService<IMemberGroupService>();
        Assert.NotNull(await groups.GetByNameAsync("Users"));
        Assert.Null(await groups.GetByNameAsync("Report Users"));
    }

    [Fact]
    public async Task Authentication_installs_its_block_and_template_without_choosing_the_hosts_sign_in_page()
    {
        using var scope = fixture.Site.CreateScope();
        var services = scope.ServiceProvider;
        Assert.Null(services.GetService<SignInComponent>());
        Assert.NotNull(services.GetService<IMemberBackOfficeLink>());
        Assert.IsType<AppHostRetiredAccountPolicy>(services.GetRequiredService<IRetiredAccountPolicy>());
        Assert.IsType<AppHostSignInLinkPolicy>(services.GetRequiredService<ISignInLinkPolicy>());
        Assert.Contains(services.GetServices<IAppBlockPlugin>(), block => block.Alias == MemberSignInBlock.BlockAlias);
        Assert.NotNull(services.GetRequiredService<IContentTypeService>().Get(MemberSignInBlock.BlockAlias));
        Assert.NotNull(await services.GetRequiredService<ITemplateService>().GetAsync("SiteSignIn"));
    }
}
