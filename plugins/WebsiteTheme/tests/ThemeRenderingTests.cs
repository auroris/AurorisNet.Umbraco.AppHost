using UmbracoAppHost.ThemeTesting;

namespace UmbracoAppHost.WebsiteTheme.Tests;

public sealed class ThemeRenderingTests : IsolatedThemeRendering
{
    [Fact]
    public Task Website_shell_preserves_site_branding_and_only_renders_page_fields_on_admitted_responses()
        => RenderAsync("website", "site-header", "site-header", withWebsiteContent: true);
}
