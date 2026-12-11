using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Testing;

/// <summary>The plugin selection used by the reference site in integration tests.</summary>
internal static class ReferenceFoundation
{
    internal static readonly ThemeLibrary[] Libraries = new[] { "Authentication", "BlockPreviews", "Pages", "PeoplePicker", "Reports", "ApplicationTheme", "WebsiteTheme" }
        .Select(name => new ThemeLibrary(typeof(IAppHostPlugin).Assembly, name)).ToArray();
}
