using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Umbraco.Cms.Api.Management.Security;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.Security;
using IdentityServer.Sso;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class IdentityServerAutoLinkTests
{
    [Fact]
    public async Task OpenID_requires_backoffice_creation_opt_in_and_preserves_member_creation_and_linked_accounts()
    {
        using var identity = new TestIdentityServer();
        var observedClaims = new List<string?>();
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(IdentityServerAutoLinkTests).Assembly,
            EnvironmentName = "Production",
            StartSettings =
            {
                ["IdentityServer:Name"] = "Native",
                ["IdentityServer:Authority"] = TestIdentityServer.Issuer,
                ["IdentityServer:ClientId"] = TestIdentityServer.ClientId,
                ["EmbeddedIdentityServer:Enabled"] = "false",
                // This scenario exercises native email linking of existing accounts.
                ["Accounts:BackOfficeUsersManagedBy"] = "Umbraco",
                ["Accounts:MembersManagedBy"] = "Umbraco",
                ["Accounts:LinkByUserNameOnFirstSignIn"] = "true",
            },
            ConfigureBuilder = builder =>
            {
                foreach (var scheme in new[] { "Umbraco.Native", "UmbracoMembers.Native" })
                    builder.Services.PostConfigure<OpenIdConnectOptions>(scheme, options =>
                    {
                        options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(identity.Metadata);
                        options.Backchannel = new HttpClient(identity, disposeHandler: false);
                    });
                builder.Services.PostConfigure<BackOfficeExternalLoginProviderOptions>("Umbraco.Native", options =>
                    options.AutoLinkOptions.OnAutoLinking = (_, info) => observedClaims.Add(info.Principal.FindFirst("department")?.Value));
                builder.Services.PostConfigure<MemberExternalLoginProviderOptions>("UmbracoMembers.Native", options =>
                    options.AutoLinkOptions.OnAutoLinking = (_, info) => observedClaims.Add(info.Principal.FindFirst("department")?.Value));
            },
            ConfigureApp = app =>
            {
                app.MapGet("/__tests/native-sessions", async (HttpContext context) => await context.Response.WriteAsJsonAsync(new
                {
                    member = (await context.AuthenticateAsync(Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme)).Succeeded,
                    backOffice = await AurorisNet.AppBlocks.Authentication.ApplicationAccessPolicy.BackOfficeTicketAsync(context) is not null,
                }));
                app.MapGet("/__tests/native-login/{audience}", async (string audience, HttpContext context) =>
                {
                    var scheme = audience == "backoffice" ? "Umbraco.Native" : "UmbracoMembers.Native";
                    var callback = "/__tests/native-callback/" + audience;
                    var properties = audience == "backoffice"
                        ? context.RequestServices.GetRequiredService<IBackOfficeSignInManager>().ConfigureExternalAuthenticationProperties(scheme, callback)
                        : context.RequestServices.GetRequiredService<IMemberSignInManager>().ConfigureExternalAuthenticationProperties(scheme, callback);
                    await context.ChallengeAsync(scheme, properties);
                });
                app.MapGet("/__tests/native-callback/{audience}", async (string audience, HttpContext context) =>
                {
                    Microsoft.AspNetCore.Identity.SignInResult result;
                    if (audience == "backoffice")
                    {
                        var manager = context.RequestServices.GetRequiredService<IBackOfficeSignInManager>();
                        var info = await manager.GetExternalLoginInfoAsync();
                        Assert.NotNull(info);
                        result = await manager.ExternalLoginSignInAsync(info, isPersistent: false);
                    }
                    else
                    {
                        var manager = context.RequestServices.GetRequiredService<IMemberSignInManager>();
                        var info = await manager.GetExternalLoginInfoAsync();
                        Assert.NotNull(info);
                        result = await manager.ExternalLoginSignInAsync(info, isPersistent: false);
                    }
                    return Results.Json(new { result.Succeeded, result.IsNotAllowed, result.IsLockedOut });
                });
            },
        }, TestContext.Current.CancellationToken);

        await SignInPages.InstallAsync(site, automaticSignIn: true);
        var schemes = await site.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        Assert.DoesNotContain(schemes, scheme => scheme.Name is "Umbraco.Windows" or "UmbracoMembers.Windows" or "Negotiate");
        var backofficeOptions = site.Services.GetRequiredService<IOptionsMonitor<BackOfficeExternalLoginProviderOptions>>().Get("Umbraco.Native");
        var memberOptions = site.Services.GetRequiredService<IOptionsMonitor<MemberExternalLoginProviderOptions>>().Get("UmbracoMembers.Native");
        Assert.False(backofficeOptions.AutoLinkOptions.AutoLinkExternalAccount);
        Assert.True(backofficeOptions.AutoLinkOptions.AllowManualLinking);
        Assert.Empty(backofficeOptions.AutoLinkOptions.DefaultUserGroups);
        Assert.True(memberOptions.AutoLinkOptions.AutoLinkExternalAccount);

        // A new Windows/OIDC identity must not silently create a backoffice user.
        const string unprovisionedSubject = "S-1-5-21-100-200-300-9100";
        const string unprovisionedEmail = "unprovisioned@native.example.invalid";
        Assert.False((await SignIn(site, identity, "backoffice", unprovisionedSubject, unprovisionedEmail))
            .GetProperty("succeeded").GetBoolean());
        Assert.Null(site.Services.GetRequiredService<IUserService>().GetByEmail(unprovisionedEmail));
        Assert.Empty(site.Services.GetRequiredService<IExternalLoginWithKeyService>()
            .Find("Umbraco.Native", unprovisionedSubject));
        Assert.Empty(observedClaims);

        // Explicit opt-in retains Umbraco's native creation and linking behavior. Members
        // need no override; their first-sign-in creation remains enabled by default.
        backofficeOptions.AutoLinkOptions = new ExternalSignInAutoLinkOptions(
            autoLinkExternalAccount: true, defaultUserGroups: [], allowManualLinking: true)
        {
            OnAutoLinking = (_, info) => observedClaims.Add(info.Principal.FindFirst("department")?.Value),
        };

        foreach (var audience in new[] { "backoffice", "member" })
        {
            var scheme = audience == "backoffice" ? "Umbraco.Native" : "UmbracoMembers.Native";
            var subject = audience == "backoffice" ? "S-1-5-21-100-200-300-9101" : "S-1-5-21-100-200-300-9102";
            var email = audience + "@native.example.invalid";
            using var browser = site.CreateClient();
            if (audience == "member")
            {
                const string page = "/sign-in/?from=portal";
                var ct = TestContext.Current.CancellationToken;
                Assert.Null(site.Services.GetRequiredService<IMemberService>().GetByEmail(email));
                using var office = await browser.GetAsync($"/__tests/login/{Constants.Security.SuperUserKey}?scheme=backoffice", ct);
                office.EnsureSuccessStatusCode();
                using var start = await browser.GetAsync(page, ct);
                Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
                using var challenge = await browser.GetAsync(start.Headers.Location, ct);
                Assert.Equal(TestIdentityServer.Issuer, challenge.Headers.Location!.GetLeftPart(UriPartial.Authority));
                using var callback = await ReturnFromProvider(browser, identity, audience, subject, email, challenge);
                using var signedIn = await browser.GetAsync(callback.Headers.Location, ct);
                Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
                Assert.Equal(page, signedIn.Headers.Location!.OriginalString);
                Assert.DoesNotContain("app-login-form", await browser.GetStringAsync(page, ct));
                var sessions = await browser.GetFromJsonAsync<JsonElement>("/__tests/native-sessions", ct);
                Assert.True(sessions.GetProperty("member").GetBoolean());
                Assert.True(sessions.GetProperty("backOffice").GetBoolean());
            }
            else
            {
                var signedIn = await SignIn(browser, identity, audience, subject, email);
                Assert.True(signedIn.GetProperty("succeeded").GetBoolean(), signedIn.ToString());
            }
            Assert.Equal("Operations", observedClaims.Last());
            var users = site.Services.GetRequiredService<IUserService>();
            var members = site.Services.GetRequiredService<IMemberService>();
            var key = audience == "backoffice" ? users.GetByEmail(email)!.Key : members.GetByEmail(email)!.Key;
            var logins = site.Services.GetRequiredService<IExternalLoginWithKeyService>();
            Assert.Equal(subject, Assert.Single(logins.GetExternalLogins(key)).ProviderKey);
            if (audience == "backoffice")
            {
                Assert.Empty(users.GetByEmail(email)!.Groups);
                var companion = members.GetByEmail(email);
                Assert.NotNull(companion);
                Assert.Equal(users.GetByEmail(email)!.Username, companion.Username);
                Assert.Empty(members.GetAllRoles(companion.Id));
                Assert.True((await SignIn(browser, identity, "member", subject, email)).GetProperty("succeeded").GetBoolean());
                Assert.Equal(companion.Key, members.GetByEmail(email)!.Key);
                var sessions = await browser.GetFromJsonAsync<JsonElement>("/__tests/native-sessions", TestContext.Current.CancellationToken);
                Assert.True(sessions.GetProperty("member").GetBoolean());
                Assert.True(sessions.GetProperty("backOffice").GetBoolean());
            }

            // An existing local account is found by email by Umbraco, regardless of its username.
            var existingEmail = "existing-" + email;
            var existingKey = audience == "backoffice"
                ? (await site.CreateUserAsync("local-" + audience, existingEmail, "Existing user")).Key
                : site.CreateMember("local-" + audience, existingEmail, "Existing member").Key;
            Assert.True((await SignIn(site, identity, audience, subject + "1", existingEmail)).GetProperty("succeeded").GetBoolean());
            Assert.Equal(existingKey.ToString(), Assert.Single(logins.Find(scheme, subject + "1")).UserId, ignoreCase: true);

            // Missing email is left to Umbraco's native validation; no synthetic account is made.
            Assert.False((await SignIn(site, identity, audience, subject + "2", null)).GetProperty("succeeded").GetBoolean());
            Assert.Empty(logins.Find(scheme, subject + "2"));

            // The OIDC guard rejects retired identities before the native callback.
            using (var scope = site.CreateScope())
            {
                if (audience == "backoffice")
                    await users.DeleteAsync(Constants.Security.SuperUserKey, key);
                else
                    Assert.True((await scope.ServiceProvider.GetRequiredService<IMemberEditingService>()
                        .DeleteAsync(key, Constants.Security.SuperUserKey)).Success);
            }
            using var retiredBrowser = site.CreateClient();
            using var retiredChallenge = await retiredBrowser.GetAsync("/__tests/native-login/" + audience, TestContext.Current.CancellationToken);
            using var retired = await ReturnFromProvider(retiredBrowser, identity, audience, subject, email, retiredChallenge);
            Assert.Contains("retired", Uri.UnescapeDataString(retired.Headers.Location!.OriginalString), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(key.ToString(), Assert.Single(logins.Find(scheme, subject)).UserId, ignoreCase: true);

            // Hosts can opt out using the standard options; linked accounts still sign in.
            if (audience == "backoffice") backofficeOptions.AutoLinkOptions = new ExternalSignInAutoLinkOptions(autoLinkExternalAccount: false);
            else memberOptions.AutoLinkOptions = new MemberExternalSignInAutoLinkOptions(autoLinkExternalAccount: false);
            Assert.False((await SignIn(site, identity, audience, subject + "3", "no-create-" + email)).GetProperty("succeeded").GetBoolean());
            Assert.Empty(logins.Find(scheme, subject + "3"));
            Assert.True((await SignIn(site, identity, audience, subject + "1", existingEmail)).GetProperty("succeeded").GetBoolean());
        }
    }

    private static async Task<JsonElement> SignIn(TestSite site, TestIdentityServer identity, string audience, string subject, string? email)
    {
        using var browser = site.CreateClient();
        return await SignIn(browser, identity, audience, subject, email);
    }

    private static async Task<JsonElement> SignIn(HttpClient browser, TestIdentityServer identity, string audience, string subject, string? email)
    {
        using var challenge = await browser.GetAsync("/__tests/native-login/" + audience);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        using var callback = await ReturnFromProvider(browser, identity, audience, subject, email, challenge);
        Assert.Equal("/__tests/native-callback/" + audience, callback.Headers.Location!.OriginalString);
        using var native = await browser.GetAsync(callback.Headers.Location);
        var body = await native.Content.ReadAsStringAsync();
        Assert.True(native.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<HttpResponseMessage> ReturnFromProvider(HttpClient browser, TestIdentityServer identity, string audience,
        string subject, string? email, HttpResponseMessage challenge)
    {
        var parameters = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        identity.Subject = subject;
        identity.Email = email;
        identity.Nonce = parameters["nonce"].ToString();
        var callback = await browser.GetAsync(QueryHelpers.AddQueryString("/signin-oidc/" + audience,
            new Dictionary<string, string?> { ["code"] = "test-code", ["state"] = parameters["state"].ToString() }));
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        return callback;
    }

    private sealed class TestIdentityServer : HttpMessageHandler
    {
        public const string Issuer = "https://identity.example.invalid";
        public const string ClientId = "native-test-client";
        private readonly RSA rsa = RSA.Create(2048);
        private readonly RsaSecurityKey key;
        public TestIdentityServer()
        {
            key = new RsaSecurityKey(rsa) { KeyId = "test-signing-key" };
            Metadata = new OpenIdConnectConfiguration
            {
                Issuer = Issuer, AuthorizationEndpoint = Issuer + "/authorize", TokenEndpoint = Issuer + "/token",
            };
            Metadata.SigningKeys.Add(key);
        }
        public OpenIdConnectConfiguration Metadata { get; }
        public string Subject { get; set; } = "";
        public string? Email { get; set; }
        public string Nonce { get; set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(Issuer + "/token", request.RequestUri!.ToString());
            var claims = new List<Claim>
            {
                new("sub", Subject), new("name", "Native test account"), new("nonce", Nonce), new("department", "Operations"),
                new("iat", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
            };
            if (Email is not null) claims.Add(new Claim("email", Email));
            var token = new JwtSecurityToken(Issuer, ClientId, claims, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(5),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { id_token = new JwtSecurityTokenHandler().WriteToken(token), access_token = "test-access-token", token_type = "Bearer", expires_in = 300 }),
            });
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) rsa.Dispose();
            base.Dispose(disposing);
        }
    }
}
