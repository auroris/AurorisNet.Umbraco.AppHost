using Umbraco.Cms.Core.Composing;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.WebsiteTheme;

public sealed class WebsiteThemePlugin : IComposer, IAppHostPlugin
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddAppHostPlugin(this);
        var theme = new SiteTheme("website", "WebsiteLayout.cshtml", "WebsiteSignIn.cshtml",
            "/App_Plugins/PaperReports/website-print.css", typeof(WebsiteThemePlugin).Assembly, "/dist/css/site.css")
        {
            SiteTemplates = ["WebsiteHome"],
            IsDefault = true,
        };
        builder.Services.AddSiteTheme(builder.Config, theme);
    }
}
