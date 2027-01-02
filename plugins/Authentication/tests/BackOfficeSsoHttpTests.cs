using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using IdentityServer.Sso;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class BackOfficeSsoHttpTests
{
    private const string Prefix = "/portal";
    private const string Api = Prefix + "/umbraco/management/api/v1/security/back-office";
    private const string Page = Prefix + "/umbraco/section/content?culture=en";
    private const string Scheme = "Umbraco.TestIdentity";

    /// <summary>The address the backoffice opens to sign in through a provider.</summary>
    private static string SignInWith(string provider) => QueryHelpers.AddQueryString(Api + "/external-login",
        new Dictionary<string, string?> { ["provider"] = provider, ["returnUrl"] = Page });

    [Fact]
    public async Task An_unlinked_sso_account_can_finish_the_native_password_login()
    {
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(BackOfficeSsoHttpTests).Assembly,
            EnvironmentName = "Production",
            VirtualPath = Prefix,
            FirstBootGroup = "Settings",
            StartSettings =
            {
                ["IdentityServer:Enabled"] = "true",
                ["IdentityServer:BackOfficeAutoLink:AutoLinkExternalAccount"] = "false",
                ["Accounts:SeedCurrentWindowsUserAsAdministrator"] = "false",
            },
        }, TestContext.Current.CancellationToken);
        using (var scope = site.App.Services.CreateScope())
        {
            var manager = scope.ServiceProvider.GetRequiredService<Umbraco.Cms.Web.Common.Security.IBackOfficeSignInManager>();
            Assert.IsAssignableFrom<SsoSignInManagerGuardProxy<Umbraco.Cms.Web.Common.Security.IBackOfficeSignInManager>>(manager);
            var options = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<OpenIdConnectOptions>>().Get("Umbraco.Domain");
            Assert.Equal(Prefix + "/signin-oidc/backoffice", options.CorrelationCookie.Path);
            Assert.Equal(options.CorrelationCookie.Path, options.NonceCookie.Path);
        }
        using var browser = new HttpClient(new HttpClientHandler
        {
            UseDefaultCredentials = true, AllowAutoRedirect = false, CookieContainer = new CookieContainer(),
        }) { BaseAddress = site.Address };
        var location = new Uri(site.Address, SignInWith("Umbraco.Domain"));
        var visited = new List<string>();
        for (var hop = 0; hop < 10 && location.AbsolutePath != Prefix + "/umbraco/login"; hop++)
        {
            visited.Add(location.AbsolutePath);
            using var response = await browser.GetAsync(location, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            location = new Uri(site.Address, response.Headers.Location!);
        }
        Assert.Contains(Prefix + "/connect/authorize", visited);
        Assert.Contains(Prefix + "/signin-oidc/backoffice", visited);
        Assert.Equal(Prefix + "/umbraco/login", location.AbsolutePath);

        var refusal = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal(SsoRefusalCodes.NoAccount, refusal[SsoRefusal.CodeParameter].ToString());
        Assert.Equal(Page, refusal["ReturnUrl"].ToString());
        using var form = await browser.GetAsync(location, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, form.StatusCode);
        Assert.Contains("<umb-auth", await form.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var login = await browser.PostAsJsonAsync(Api + "/login", new { username = site.AdminUserName.ToUpperInvariant(), password = site.AdminPassword }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        await AssertSignedIn(browser);
    }

    [Fact]
    public async Task Discovery_outage_falls_back_to_native_password_and_two_factor_login_without_repeating_sso()
    {
        var metadata = new UnavailableMetadata();
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(BackOfficeSsoHttpTests).Assembly,
            EnvironmentName = "Production",
            VirtualPath = Prefix,
            FirstBootGroup = "Settings",
            StartSettings =
            {
                ["BackOfficeLogin:DefaultFlow"] = "Auto",
                ["IdentityServer:Enabled"] = "true",
                ["IdentityServer:Name"] = "Test Identity",
                ["IdentityServer:Authority"] = "https://identity.example.invalid",
                ["IdentityServer:BackOfficeEnabled"] = "true",
                ["IdentityServer:MemberEnabled"] = "false",
                ["IdentityServer:DenyLocalLogin"] = "false",
                ["EmbeddedIdentityServer:Enabled"] = "false",
                ["Accounts:BackOfficeUsersManagedBy"] = "Umbraco",
                ["Accounts:MembersManagedBy"] = "Umbraco",
            },
            ConfigureBuilder = builder =>
            {
                builder.Services.PostConfigure<OpenIdConnectOptions>(Scheme, options => options.ConfigurationManager = metadata);
                builder.Services.AddSingleton<TestTwoFactorProvider>();
                builder.Services.AddSingleton<ITwoFactorProvider>(services => services.GetRequiredService<TestTwoFactorProvider>());
                // After Umbraco's own configuration of these options, which this callback precedes.
                builder.Services.PostConfigure<BackOfficeIdentityOptions>(options =>
                    options.Tokens.ProviderMap[TestTwoFactorProvider.Name] = new TokenProviderDescriptor(typeof(TestTwoFactorProvider)));
            },
        }, TestContext.Current.CancellationToken);
        using (var browser = site.CreateClient())
        {
            await OpenFallback(browser);
            Assert.Equal(1, metadata.Calls);
            using var wrongPassword = await browser.PostAsJsonAsync(Api + "/login", new { username = site.AdminUserName, password = "An incorrect password" }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
            Assert.Null(wrongPassword.Headers.Location);
            Assert.Equal(1, metadata.Calls);

            using var login = await browser.PostAsJsonAsync(Api + "/login", new { username = site.AdminUserName, password = site.AdminPassword }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.True(login.SetsBackOfficeLoginCookie(site.Services));
            await AssertSignedIn(browser);
            Assert.Equal(1, metadata.Calls);
        }

        // Turn on a real native two-factor provider, then repeat from a browser with no cookies.
        using (var scope = site.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ITwoFactorLoginService>().SaveAsync(new TwoFactorLogin
            {
                UserOrMemberKey = Constants.Security.SuperUserKey, ProviderName = TestTwoFactorProvider.Name,
                Secret = "test-only-secret", Confirmed = true,
            });
        using (var browser = site.CreateClient())
        {
            await OpenFallback(browser);
            Assert.Equal(2, metadata.Calls);
            using var login = await browser.PostAsJsonAsync(Api + "/login", new { username = site.AdminUserName, password = site.AdminPassword }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.PaymentRequired, login.StatusCode);
            Assert.Contains(TestTwoFactorProvider.Name, await login.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.False(login.SetsBackOfficeLoginCookie(site.Services));
            Assert.Equal(2, metadata.Calls);

            using var verify = await browser.PostAsJsonAsync(Api + "/verify-2fa", new
            {
                provider = TestTwoFactorProvider.Name, code = TestTwoFactorProvider.Code, isPersistent = true, rememberClient = false,
            }, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(verify.IsSuccessStatusCode, await verify.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            await AssertSignedIn(browser);
            Assert.Equal(2, metadata.Calls);
        }
    }

    /// <summary>Starts single sign-on for <see cref="Page"/>, which fails and ends at the password form for the same page.</summary>
    private static async Task OpenFallback(HttpClient browser)
    {
        using var response = await browser.GetAsync(SignInWith(Scheme));
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        var location = new Uri(browser.BaseAddress!, response.Headers.Location!);
        Assert.Equal(Prefix + "/umbraco/login", location.AbsolutePath);
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Contains("unavailable", query[SsoRefusal.DeniedParameter].ToString());
        Assert.Equal(Page, query["ReturnUrl"].ToString());
        using var form = await browser.GetAsync(location);
        var html = await form.Content.ReadAsStringAsync();
        Assert.True(form.IsSuccessStatusCode, html);
        Assert.Contains("<umb-auth", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/umbraco/login/login.js", html, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task AssertSignedIn(HttpClient browser)
    {
        using var user = await browser.GetAsync(Prefix + "/umbraco/management/api/v1/user/current");
        var body = await user.Content.ReadAsStringAsync();
        Assert.True(user.IsSuccessStatusCode, body);
        Assert.Contains("admin@localhost.local", body, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class UnavailableMetadata : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public int Calls { get; private set; }
        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancellationToken)
        {
            Calls++;
            throw new HttpRequestException("Test discovery outage.");
        }
        public void RequestRefresh() { }
    }

    public sealed class TestTwoFactorProvider : IUserTwoFactorTokenProvider<BackOfficeIdentityUser>, ITwoFactorProvider
    {
        public const string Name = "Fallback test authenticator";
        public const string Code = "123456";
        public string ProviderName => Name;
        public Task<string> GenerateAsync(string purpose, UserManager<BackOfficeIdentityUser> manager, BackOfficeIdentityUser user) => Task.FromResult(Code);
        public Task<bool> ValidateAsync(string purpose, string token, UserManager<BackOfficeIdentityUser> manager, BackOfficeIdentityUser user) => Task.FromResult(token == Code);
        public Task<bool> CanGenerateTwoFactorTokenAsync(UserManager<BackOfficeIdentityUser> manager, BackOfficeIdentityUser user) => Task.FromResult(true);
        public Task<ISetupTwoFactorModel> GetSetupDataAsync(Guid userOrMemberKey, string secret) => throw new NotSupportedException();
        public bool ValidateTwoFactorPIN(string secret, string token) => token == Code;
        public bool ValidateTwoFactorSetup(string secret, string token) => token == Code;
    }
}
