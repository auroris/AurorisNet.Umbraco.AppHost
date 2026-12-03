using System.Reflection;

namespace UmbracoAppHost.Testing;

/// <summary>The plugin selection used by the reference site in integration tests.</summary>
internal static class ReferenceFoundation
{
    internal static readonly Assembly[] Assemblies = new[] { "Authentication", "BlockPreviews", "Pages", "PeoplePicker", "Reports", "ApplicationTheme", "WebsiteTheme" }
        .Select(name => Assembly.Load("UmbracoAppHost." + name)).ToArray();
}
