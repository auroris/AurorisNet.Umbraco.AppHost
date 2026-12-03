using UmbracoAppHost.ThemeTesting;

namespace UmbracoAppHost.ApplicationTheme.Tests;

public sealed class ThemeRenderingTests : IsolatedThemeRendering
{
    [Fact]
    public Task Sign_in_layout_includes_the_component_body_and_its_stylesheet()
        => RenderAsync("application", "app-main", "app-signin-page", registerSignIn: true, verifyLayout: (html, signIn) =>
        {
            Assert.Matches("""<link\b(?=[^>]*href="/portal/dist/css/app\.css)(?=[^>]*nonce="theme-test-nonce")[^>]*>""", html);
            if (!signIn)
                Assert.Matches("""<script\b(?=[^>]*src="/portal/dist/scripts/app\.js)(?=[^>]*nonce="theme-test-nonce")[^>]*>""", html);
        });
}
