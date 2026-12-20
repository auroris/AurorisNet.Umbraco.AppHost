using UmbracoAppHost.Website;

namespace UmbracoAppHost.Pages.Tests;

public sealed class SiteMenuTests
{
    /// <summary>A signed-in member without an email address or a profile page.</summary>
    private static readonly Dictionary<string, string?> Visitor = new(StringComparer.OrdinalIgnoreCase)
    {
        ["user.name"] = "Dana Reader",
        ["user.email"] = "",
        ["user.profile"] = null,
        ["user.signout"] = "/portal/application/account/logout",
    };

    [Theory]
    [InlineData("Signed in as {{user.name}}", "Signed in as Dana Reader")]
    [InlineData("{{ user.name }}", "Dana Reader")]
    [InlineData("{{user.name}} ({{user.name}})", "Dana Reader (Dana Reader)")]
    [InlineData("{{user.signout}}", "/portal/application/account/logout")]
    [InlineData("Contact us", "Contact us")]
    [InlineData("", "")]
    [InlineData(null, "")]
    // A token nobody knows stays as typed, so a typing mistake shows instead of hiding the entry.
    [InlineData("{{user.nmae}}", "{{user.nmae}}")]
    [InlineData("{user.name}", "{user.name}")]
    [InlineData("{{user name}}", "{{user name}}")]
    // A known token without a value for this visitor hides the whole entry, whatever else the text holds.
    [InlineData("{{user.email}}", null)]
    [InlineData("{{user.profile}}", null)]
    [InlineData("{{user.name}} <{{user.email}}>", null)]
    public void A_token_takes_the_visitors_value_stays_as_typed_when_unknown_and_hides_its_entry_when_empty(string? text, string? expected)
        => Assert.Equal(expected, SiteMenu.Replace(text, Visitor));
}
