using Umbraco.Cms.Core.Composing;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.ApplicationTheme;

public sealed class ApplicationThemePlugin : IComposer, IAppHostPlugin
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddAppHostPlugin(this);
        var theme = new SiteTheme("application", "AppMaster.cshtml", "AppSignIn.cshtml",
            "/App_Plugins/PaperReports/application-print.css", typeof(ApplicationThemePlugin).Assembly, "/dist/css/app.css")
        {
            SiteTemplates = ["ApplicationSite"],
        };
        builder.Services.AddSiteTheme(builder.Config, theme);
    }
}
