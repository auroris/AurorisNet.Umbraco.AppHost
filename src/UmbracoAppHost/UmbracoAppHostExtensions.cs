using AurorisNet.AppBlocks;
using AurorisNet.AppBlocks.Attachments;
using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.Documents;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PageMedia;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.HostedServices;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using Umbraco.Cms.Infrastructure.Notifications;
using Umbraco.Cms.Infrastructure.Services;
using Umbraco.Cms.Web.Common.ApplicationBuilder;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;
using uSync.BackOffice;
using uSync.BackOffice.Configuration;
using uSync.Core.Mapping;
using uSync.Core.Mapping.Mappers;

namespace UmbracoAppHost;

/// <summary>
/// The two calls a site makes to get everything the base provides: <see cref="AddUmbracoAppHost"/>
/// while services are registered and <see cref="UseUmbracoAppHostAsync"/> once the application is built.
/// </summary>
public static class UmbracoAppHostExtensions
{
    /// <summary>
    /// Initializes a clean site with the shared services, views and base definitions.
    /// </summary>
    public static WebApplicationBuilder AddUmbracoAppHost(
        this WebApplicationBuilder builder, Action<AppBlocksBuilder>? configureConnections = null)
        => AddManagedSite(builder, configureConnections, out _);

    private static WebApplicationBuilder AddManagedSite(WebApplicationBuilder builder,
        Action<AppBlocksBuilder>? configureConnections, out AppHostInstance instance,
        Action<WebApplicationBuilder, AppHostStartupReport>? checkNewInstallation = null, AppHostStartupReport? report = null)
    {
        report ??= new AppHostStartupReport();
        builder.Services.AddSingleton(report);
        instance = InstanceConfiguration.Apply(builder, report, checkNewInstallation);
        try
        {
            builder.WebHost.UseStaticWebAssets();
            builder.CreateUmbracoBuilder()
                .AddBackOffice()
                .AddWebsite()
                .AddComposers()
                .AddUmbracoAppHost(builder.Configuration, connections =>
                {
                    // The site's Schema folder, if it has one, before the site's own registrations, which may replace it.
                    if (AppHostProject.SiteSchema(builder.ProjectRoot()) is { } schema)
                    {
                        var name = AppHostProject.SchemaConnection(builder.Configuration);
                        connections.AddApplicationDatabase(name, schema,
                            name.Equals(ConnectionCatalog.ApplicationConnection, StringComparison.OrdinalIgnoreCase) ? ConnectionCatalog.ApplicationDatabaseFile : null);
                    }
                    configureConnections?.Invoke(connections);
                })
                .Build();
            InstanceConfiguration.WriteCaptureState(builder, instance);
            return builder;
        }
        catch
        {
            instance.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <see cref="AddUmbracoAppHost(WebApplicationBuilder, Action{AppBlocksBuilder}?)"/> with the host's own
    /// registrations: <typeparamref name="THost"/>'s services first, then its connections and
    /// <paramref name="configureConnections"/>. When <typeparamref name="THost"/>'s assembly embeds <c>Views/</c> or
    /// <c>uSync/</c> via an embedded files manifest, it is automatically registered as a <see cref="ThemeLibrary"/>.
    /// </summary>
    public static WebApplicationBuilder AddUmbracoAppHost<THost>(
        this WebApplicationBuilder builder, Action<AppBlocksBuilder>? configureConnections = null) where THost : IUmbracoAppHost
        => AddManagedSite<THost>(builder, configureConnections, out _);

    internal static WebApplicationBuilder AddManagedSite<THost>(WebApplicationBuilder builder,
        Action<AppBlocksBuilder>? configureConnections, out AppHostInstance instance, AppHostStartupReport? report = null) where THost : IUmbracoAppHost
    {
        THost.ConfigureServices(builder);
        var hostAssembly = typeof(THost).Assembly;
        builder.Services.AddSingleton(new ReleaseApplication(hostAssembly));
        if (ThemeLibrary.HasEmbeddedContent(hostAssembly)
            && !builder.Services.Any(d => d.ServiceType == typeof(ThemeLibrary) && d.ImplementationInstance is ThemeLibrary existing && existing.Assembly == hostAssembly))
            builder.Services.AddSingleton(new ThemeLibrary(hostAssembly));
        return AddManagedSite(builder, connections =>
        {
            THost.ConfigureConnections(builder, connections);
            configureConnections?.Invoke(connections);
        }, out instance, THost.CheckNewInstallation, report);
    }

    /// <summary>
    /// Registers the host's installation, rendering and AppBlocks services and runs the discovered plugins.
    /// Call after <c>AddComposers()</c> so composer contributions are available.
    /// </summary>
    /// <param name="configureConnections">Registers the site's own connections, for example an application database.</param>
    public static IUmbracoBuilder AddUmbracoAppHost(
        this IUmbracoBuilder builder,
        IConfiguration configuration,
        Action<AppBlocksBuilder>? configureConnections = null)
    {
        SiteHosting.ApplyVirtualPath(configuration);
        builder.Services.AddAppHostStartupCheck<UmbracoStartupCheck>();
        var managed = builder.Services.Any(s => s.ServiceType == typeof(AppHostInstance));
        var registrations = builder.Services.Select(service => service.ImplementationInstance)
            .OfType<AppHostPluginRegistration>().ToArray();
        builder.Services.AddSingleton(registrations);
        var foundation = registrations.Select(registration => ThemeLibrary.For(registration.Plugin.GetType())).Distinct().ToArray();
        ReinstallPlugin.Register(builder, managed, new ReinstallBaseline(foundation), AppBlocksDefinitionImport.Skipped);
        SharedViews.Configure(builder.Services);
        builder.Services.AddSingleton<SiteHealthEndpoint>();
        SiteResponses.AddServices(builder.Services);
        // Umbraco initializes publication state before uSync imports, so installation needs a
        // default language. Further languages and their settings come from the saved export.
        builder.Services.Configure<InstallDefaultDataSettings>(Umbraco.Cms.Core.Constants.Configuration.NamedOptions.InstallDefaultData.Languages,
            settings =>
            {
                if (configuration.GetSection("Umbraco:CMS:InstallDefaultData:Languages").Exists()) return;
                settings.InstallData = InstallDefaultDataOption.Values;
                settings.Values = new HashSet<string> { "en" };
            });
        builder.Services.AddOptions<uSyncSettings>().Configure(settings =>
        {
            settings.ImportOnFirstBoot = configuration.GetValue("uSync:Settings:ImportOnFirstBoot", true);
            settings.FirstBootGroup = configuration["uSync:Settings:FirstBootGroup"] ?? "All";
        });
        // It writes a member group as a number, which Umbraco no longer stores. A list of allowed groups then leaves the export
        // empty, and a reinstall opens to every member what the list restricted. Without it uSync writes the groups' keys.
        builder.WithCollectionBuilder<SyncValueMapperCollectionBuilder>().Remove<MemberGroupPickerMapper>();
        builder.Services.AddSingleton(provider => new StartupMaterializer(
            provider.GetRequiredService<IWebHostEnvironment>(),
            provider.GetRequiredService<InstanceViews>(),
            configuration,
            provider.GetRequiredService<IOptions<uSyncSettings>>(),
            provider.GetRequiredService<ILoggerFactory>(),
            provider.GetServices<ThemeLibrary>(),
            registrations,
            managed,
            foundation));
        builder.Services.Insert(0, ServiceDescriptor.Singleton<INotificationHandler<UnattendedInstallNotification>>(provider => provider.GetRequiredService<StartupMaterializer>()));
        builder.Services.Insert(0, ServiceDescriptor.Singleton<INotificationHandler<UmbracoApplicationStartingNotification>>(provider => provider.GetRequiredService<StartupMaterializer>()));
        builder.Services.Insert(0, ServiceDescriptor.Singleton<INotificationHandler<uSyncImportStartingNotification>>(provider => provider.GetRequiredService<StartupMaterializer>()));
        builder.Services.AddControllersWithViews()
            .AddApplicationPart(typeof(Umbraco.Cms.Web.Common.Controllers.RenderController).Assembly)
            .AddApplicationPart(typeof(UmbracoAppHostExtensions).Assembly);
        var owned = builder.Services.Select(service => service.ImplementationInstance).OfType<SiteOwnedDefinition>()
            .Select(definition => definition.Key).ToArray();
        builder.AddAppBlocks(appBlocks =>
            {
                appBlocks.SiteOwnsDefinition(owned);
                configureConnections?.Invoke(appBlocks);
            })
            // AppBlocks' definitions exist before uSync imports what uses them, and only AppBlocks changes them.
            .AddNotificationAsyncHandler<uSyncImportStartingNotification, AppBlocksDefinitionImport>()
            .AddNotificationAsyncHandler<uSyncImportingItemNotification, AppBlocksDefinitionImport>()
            // Run application installers after uSync has imported the combined first-boot folder.
            .AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, SiteDefinitions>()
            .AddNotificationAsyncHandler<RecurringBackgroundJobExecutingNotification, HeldRecurringJobs>();
        builder.Services.AddSingleton<StartupGate>();
        // An import saves every page. PageMedia would take that for an editor's save and file the last day's uploads again, even
        // those an editor had moved out of a page's folder.
        builder.Services.AddOptions<PageMediaSettings>().PostConfigure<ReinstallUpgrade, StartupGate>((settings, upgrade, gate) =>
            settings.Enabled &= !upgrade.InstalledUmbraco || gate.HasStarted);
        AppHostServices.Decorate<IDistributedJobService>(builder.Services, (jobs, services) =>
            new HeldDistributedJobs(jobs, services.GetRequiredService<StartupGate>()));
        AppHostServices.Decorate<IBackgroundTaskQueue>(builder.Services, (queue, services) =>
            new HeldTaskQueue(queue, services.GetRequiredService<StartupGate>()));

        // The companion constructor sets AppBlocksDb. Start with an unset store so an explicit
        // choice of that same connection in configuration or a Configure callback is preserved.
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IConfigureOptions<AttachmentSettings>>(
            new ConfigureNamedOptions<AttachmentSettings>(Options.DefaultName, settings => settings.Connection = "")));
        builder.Services.AddOptions<AttachmentSettings>().PostConfigure<AppBlocksBuilder, ConnectionCatalog>((options, appBlocks, catalog) =>
        {
            if (string.IsNullOrWhiteSpace(options.Connection))
                options.Connection = AppHostServices.SingleApplicationDatabase(appBlocks, catalog) ?? ConnectionCatalog.AttachmentsConnection;
        });
        builder.Services.AddSingleton<AppBlocksDefinitions>();
        builder.AddAppBlocksDocuments();
        builder.Services.AddSingleton(SiteThemeCatalog.Create);
        var presentation = builder.Services.Last(service => !service.IsKeyedService && service.ServiceType == typeof(IDocumentPresentationProvider));
        // Apply site branding only to the companion's native default. Hosts may supply their own
        // provider before composer discovery, and can add a theme after AppHost registration.
        if (presentation.ImplementationType?.Assembly == typeof(AppBlocksDocumentsExtensions).Assembly)
            AppHostServices.Decorate<IDocumentPresentationProvider>(builder.Services, presentation, (native, services) =>
                services.GetRequiredService<SiteThemeCatalog>().Themes.Count == 0
                    ? native : ActivatorUtilities.CreateInstance<AppHostDocumentPresentation>(services));
        foreach (var registration in registrations) registration.Plugin.ConfigureServices(builder, configuration);
        PluginDiscovery.ApplySelection(builder, registrations.Select(r => r.Plugin.GetType()).ToHashSet());
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, ApplicationsStarted>();
        return builder;
    }

    /// <summary>
    /// Runs startup checks, prepares a managed installation and boots Umbraco. Registers the backoffice
    /// and website middleware and endpoints, followed by contributions from enabled plugins and the site's
    /// callbacks. Call after <c>Build()</c> and before <c>RunAsync()</c>.
    /// </summary>
    public static Task<WebApplication> UseUmbracoAppHostAsync(
        this WebApplication app,
        Action<IUmbracoApplicationBuilderContext>? configureMiddleware = null,
        Action<IUmbracoEndpointBuilderContext>? configureEndpoints = null)
        => UseAppAsync(app, configureMiddleware, configureEndpoints, null);

    private static async Task<WebApplication> UseAppAsync(WebApplication app,
        Action<IUmbracoApplicationBuilderContext>? configureMiddleware,
        Action<IUmbracoEndpointBuilderContext>? configureEndpoints,
        Action<WebApplication>? configureApp)
    {
        var instance = app.Services.GetService<AppHostInstance>();
        var report = app.Services.GetService<AppHostStartupReport>() ?? new AppHostStartupReport();
        SiteHosting.Check(app, report);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var stopping = app.Lifetime.ApplicationStopping;
            foreach (var registration in scope.ServiceProvider.GetServices<StartupCheckRegistration>())
            {
                try
                {
                    var check = (IAppHostStartupCheck)scope.ServiceProvider.GetRequiredService(registration.CheckType);
                    await check.CheckAsync(report, stopping);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    app.Logger.LogError(error, "Startup check {Check} failed", registration.CheckType.FullName);
                    report.AddProblem("A site requirement could not be checked.", "Check the host log for the failing startup check and correct the error.");
                }
            }
        }
        report.ThrowIfBlocked();
        app.Services.GetRequiredService<StartupMaterializer>().EnsureInitialized();
        if (instance is not null)
        {
            // uSync's native merge trackers construct Umbraco serializers. BootUmbracoAsync
            // normally sets this provider after our pre-boot inspection has already run.
            Umbraco.Cms.Core.DependencyInjection.StaticServiceProvider.Instance = app.Services;
            var working = Path.Combine(instance.Root, "uSync");
            var hostExport = USyncFiles.HostExport(app.Configuration, app.Environment.ContentRootPath, working);
            var themes = app.Services.GetServices<ThemeLibrary>();
            try
            {
                await ReinstallPlugin.PrepareAsync(app, instance.Root, hostExport, themes, folder =>
                {
                    var check = new AppHostStartupReport();
                    InstanceConfiguration.CheckWritableDirectory(folder, "the uSync folder", check);
                    check.ThrowIfBlocked();
                });
            }
            catch (ReinstallFailure error)
            {
                var remedy = app.Services.GetRequiredService<ReinstallUpgrade>().FirstInstallation
                    ? $"{error.Remedy} {ReinstallPlugin.StartAgain(instance.Root)}" : error.Remedy;
                throw new StartupFailure(new(error.Description, remedy), error.Message, error.InnerException ?? error);
            }
            var upgrade = app.Services.GetService<ReinstallUpgrade>();
            var mode = upgrade is null ? "Normal start"
                : upgrade.Closed ? "Upgrade by reinstall"
                : upgrade.InstalledUmbraco ? "Fresh install"
                : "Normal start";
            if (mode == "Fresh install")
            {
                var adminEmail = app.Configuration["Umbraco:CMS:Unattended:UnattendedUserEmail"];
                app.Logger.LogInformation("AppHost starting ({Mode}). Site data: {DataRoot}. Initial administrator: {AdminEmail} (password in {SettingsPath}).",
                    mode, instance.Root, adminEmail, instance.SettingsPath);
            }
            else
            {
                app.Logger.LogInformation("AppHost starting ({Mode}). Site data: {DataRoot}. Settings: {SettingsPath}",
                    mode, instance.Root, instance.SettingsPath);
            }
        }
        await app.BootUmbracoAsync();
        if (instance is not null)
        {
            try { File.Delete(Path.Combine(instance.Root, ".apphost", "last-startup-failure.txt")); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var proxy = app.Configuration.GetSection("UmbracoAppHost:ReverseProxy");
        if (proxy.Exists())
        {
            if (app.Configuration.GetValue<bool>("FORWARDEDHEADERS_ENABLED"))
                throw new InvalidOperationException("Unset ASPNETCORE_FORWARDEDHEADERS_ENABLED when using UmbracoAppHost:ReverseProxy.");
            app.UseForwardedHeaders(ProxyHeaders(proxy));
        }
        SiteResponses.Use(app);
        configureApp?.Invoke(app);
        if (app.Configuration.GetValue<bool>("UmbracoAppHost:RedirectToHttps"))
            app.UseHttpsRedirection();

        var registrations = app.Services.GetRequiredService<AppHostPluginRegistration[]>();
        app.UseUmbraco()
            .WithMiddleware(u =>
            {
                u.UseBackOffice();
                u.UseWebsite();
                foreach (var registration in registrations) registration.Plugin.ConfigureMiddleware(u);
                configureMiddleware?.Invoke(u);
            })
            .WithEndpoints(u =>
            {
                u.UseBackOfficeEndpoints();
                u.UseWebsiteEndpoints();
                SiteHealthEndpoint.Map(u.EndpointRouteBuilder, app.Configuration);
                foreach (var registration in registrations) registration.Plugin.ConfigureEndpoints(u);
                configureEndpoints?.Invoke(u);
            });

        return app;
    }

    /// <summary><see cref="UseUmbracoAppHostAsync"/> with <typeparamref name="THost"/>'s middleware and endpoints.</summary>
    public static Task<WebApplication> UseUmbracoAppHostAsync<THost>(this WebApplication app) where THost : IUmbracoAppHost
        => UseAppAsync(app, THost.ConfigureMiddleware, THost.ConfigureEndpoints, THost.ConfigureApp);

    internal static ForwardedHeadersOptions ProxyHeaders(IConfigurationSection proxy)
    {
        var addresses = proxy.GetSection("KnownProxies").Get<string[]>() ?? [];
        var networks = proxy.GetSection("KnownNetworks").Get<string[]>() ?? [];
        var hosts = proxy.GetSection("AllowedHosts").Get<string[]>() ?? [];
        var limit = proxy.GetValue("ForwardLimit", 1);
        if (addresses.Length + networks.Length == 0 || limit < 1 || hosts.Length == 0
            || hosts.Any(host => Uri.CheckHostName(host) == UriHostNameType.Unknown || host.Contains('*')))
            throw new InvalidOperationException("UmbracoAppHost:ReverseProxy requires trusted proxies or networks, exact allowed hosts and a positive forward limit.");

        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
            ForwardLimit = limit,
        };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var address in addresses)
            options.KnownProxies.Add(System.Net.IPAddress.TryParse(address, out var proxyAddress) ? proxyAddress
                : throw new InvalidOperationException($"UmbracoAppHost:ReverseProxy:KnownProxies has '{address}', which is not an IP address."));
        foreach (var network in networks)
            options.KnownIPNetworks.Add(System.Net.IPNetwork.TryParse(network, out var proxyNetwork) ? proxyNetwork
                : throw new InvalidOperationException($"UmbracoAppHost:ReverseProxy:KnownNetworks has '{network}', which is not a network in CIDR notation such as 10.0.0.0/8."));
        foreach (var host in hosts) options.AllowedHosts.Add(host);
        return options;
    }
}
