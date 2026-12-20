using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using UmbracoAppHost.Authentication;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;
using IdentityServer.Sso;

namespace UmbracoAppHost.Tests;

public sealed class BackOfficeLoginFlowTests
{
    /// <summary>
    /// The sign-in a site gets when it configures none, from the defaults this host ships: a production site sends its
    /// editors straight to the identity server, and a site in hosting debug mode shows them the login form.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_shipped_defaults_sign_editors_in_through_the_identity_server_except_in_debug_mode(bool debug, bool redirects)
    {
        var defaults = new ManagedSiteDefaults();
        defaults.Add(typeof(AuthenticationPlugin).Assembly, ThemeLibrary.For(typeof(AuthenticationPlugin)).Name + ".defaults.json", required: true);
        var configuration = new ConfigurationBuilder().Add(defaults).Build();
        var login = Options.Create(configuration.GetSection("BackOfficeLogin").Get<BackOfficeLoginSettings>()!);
        var identityServer = Options.Create(configuration.GetSection(IdentityServerSettings.SectionName).Get<IdentityServerSettings>()!);
        var hosting = Options.Create(new HostingSettings { Debug = debug });
        var reader = new SsoPackageManifestReader(new SsoProviderCatalog(identityServer), login, hosting, identityServer);

        var manifest = Assert.Single(await reader.ReadPackageManifestsAsync());
        var provider = Assert.Single(manifest.Extensions!.Cast<JsonElement>());
        Assert.Equal("Umbraco.Domain", provider.GetProperty("forProviderName").GetString());
        Assert.Equal(redirects, provider.GetProperty("meta").GetProperty("behavior").GetProperty("autoRedirect").GetBoolean());
    }
}
