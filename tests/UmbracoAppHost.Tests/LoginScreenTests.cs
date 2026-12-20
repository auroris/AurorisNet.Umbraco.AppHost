using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Infrastructure.Manifest;

namespace UmbracoAppHost.Tests;

/// <summary>The backoffice login screen's branding, which a theme supplies and a site can override.</summary>
public sealed class LoginScreenTests
{
    [Fact]
    public void A_site_keeps_the_login_image_it_configured_and_takes_the_themes_for_the_others()
    {
        var configuration = Configuration(("Umbraco:CMS:Content:LoginLogoImage", "site/logo.svg"));
        var services = new ServiceCollection();
        services.Configure<ContentSettings>(configuration.GetSection("Umbraco:CMS:Content"));
        // The theme's registration runs after the site's settings are bound, so it has to leave what the site set.
        services.AddLoginScreen(configuration, "theme/logo.svg", "theme/panel.jpg");
        using var provider = services.BuildServiceProvider();
        var content = provider.GetRequiredService<IOptions<ContentSettings>>().Value;
        Assert.Equal("site/logo.svg", content.LoginLogoImage);
        Assert.Equal("theme/logo.svg", content.LoginLogoImageAlternative);
        Assert.Equal("theme/panel.jpg", content.LoginBackgroundImage);
    }

    [Fact]
    public async Task The_login_manifest_greets_in_both_languages_with_the_last_branding_registered()
    {
        var configuration = Configuration();
        Assert.Empty(await new AppHostLoginManifest(configuration, []).ReadPackageManifestsAsync());

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLoginScreen(configuration, new LoginBranding("library/logo.svg", "library/panel.jpg", Greeting: "Library greeting"));
        services.AddLoginScreen(configuration, new LoginBranding("site/logo.svg", "site/panel.jpg", "site/backdrop.jpg", "Welcome", "Bienvenue"));
        using var provider = services.BuildServiceProvider();
        // Two brandings still make one manifest.
        var manifest = Assert.Single(await Assert.Single(provider.GetServices<IPackageManifestReader>()).ReadPackageManifestsAsync());
        Assert.Equal("UmbracoAppHost.Login", manifest.Id);
        // The login screen is shown to someone who has not signed in.
        Assert.True(manifest.AllowPublicAccess);
        Assert.Equal(new Dictionary<string, string> { ["en-US"] = "Welcome", ["en-GB"] = "Welcome", ["fr-FR"] = "Bienvenue" }, Greetings(manifest.Extensions));
        Assert.Equal("site/backdrop.jpg", Backdrop(manifest.Extensions));
        Assert.Equal("site/logo.svg", provider.GetRequiredService<IOptions<ContentSettings>>().Value.LoginLogoImage);
    }

    [Fact]
    public async Task A_sites_configuration_section_overrides_the_brandings_greetings_and_backdrop()
    {
        var branding = new LoginBranding("logo.svg", "panel.jpg", "theme/backdrop.jpg", "Welcome", "Bienvenue", ConfigurationSection: "Portal:Login");
        var overridden = Assert.Single(await new AppHostLoginManifest(Configuration(
            ("Portal:Login:Greeting", " Hello "), ("Portal:Login:FrenchGreeting", "Bonjour"), ("Portal:Login:BackdropImage", "portal/backdrop.jpg")), [branding]).ReadPackageManifestsAsync());
        Assert.Equal(new Dictionary<string, string> { ["en-US"] = "Hello", ["en-GB"] = "Hello", ["fr-FR"] = "Bonjour" }, Greetings(overridden.Extensions));
        Assert.Equal("portal/backdrop.jpg", Backdrop(overridden.Extensions));

        // A setting left blank is no setting.
        var blank = Assert.Single(await new AppHostLoginManifest(Configuration(
            ("Portal:Login:Greeting", " "), ("Portal:Login:FrenchGreeting", ""), ("Portal:Login:BackdropImage", "  ")), [branding]).ReadPackageManifestsAsync());
        Assert.Equal(new Dictionary<string, string> { ["en-US"] = "Welcome", ["en-GB"] = "Welcome", ["fr-FR"] = "Bienvenue" }, Greetings(blank.Extensions));
        Assert.Equal("theme/backdrop.jpg", Backdrop(blank.Extensions));

        // Without a greeting the screen keeps Umbraco's own, and still gets its appearance.
        var plain = Assert.Single(await new AppHostLoginManifest(Configuration(), [new LoginBranding("logo.svg", "panel.jpg")]).ReadPackageManifestsAsync());
        Assert.Empty(Greetings(plain.Extensions));
        Assert.Null(Backdrop(plain.Extensions));
    }

    /// <summary>The greeting of each culture; Umbraco shows one of seven keys by the day of the week, so all seven have to say it.</summary>
    private static Dictionary<string, string> Greetings(object[] extensions)
    {
        var greetings = new Dictionary<string, string>();
        foreach (var extension in extensions.Cast<JsonElement>().Where(extension => extension.GetProperty("type").GetString() == "localization"))
        {
            var meta = extension.GetProperty("meta");
            var days = meta.GetProperty("localizations").GetProperty("login").EnumerateObject().ToArray();
            Assert.Equal(Enumerable.Range(0, 7).Select(day => "greeting" + day), days.Select(day => day.Name));
            greetings.Add(meta.GetProperty("culture").GetString()!, Assert.Single(days.Select(day => day.Value.GetString()!).Distinct()));
        }
        return greetings;
    }

    private static string? Backdrop(object[] extensions)
        => Assert.Single(extensions.Cast<JsonElement>(), extension => extension.GetProperty("type").GetString() == "appEntryPoint")
            .GetProperty("meta").GetProperty("backdropImage").GetString();

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.Select(setting => KeyValuePair.Create(setting.Key, setting.Value))).Build();
}
