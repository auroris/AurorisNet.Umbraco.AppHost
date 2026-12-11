using Umbraco.Cms.Web.Common.ApplicationBuilder;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost;

/// <summary>A composer's contributions to the AppHost service collection and request pipeline.</summary>
public interface IAppHostPlugin
{
    void ConfigureServices(IUmbracoBuilder builder, IConfiguration configuration) { }
    void ConfigureMiddleware(IUmbracoApplicationBuilderContext umbraco) { }
    void ConfigureEndpoints(IUmbracoEndpointBuilderContext umbraco) { }
}

public static class AppHostPluginExtensions
{
    public static IUmbracoBuilder AddAppHostPlugin(this IUmbracoBuilder builder, IAppHostPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(plugin);
        var type = plugin.GetType();
        if (builder.Services.Any(service => service.ImplementationInstance is AppHostPluginRegistration existing
            && existing.Plugin.GetType() == type)) return builder;

        builder.Services.AddSingleton(new AppHostPluginRegistration(plugin));
        var library = ThemeLibrary.For(type);
        if (builder.Config is IConfigurationRoot configuration)
            configuration.Providers.OfType<ManagedSiteDefaults>().SingleOrDefault()
                ?.Add(type.Assembly, library.Name + ".defaults.json");
        ThemeLibrary.Register(builder.Services, library);
        return builder;
    }
}

internal sealed record AppHostPluginRegistration(IAppHostPlugin Plugin);
