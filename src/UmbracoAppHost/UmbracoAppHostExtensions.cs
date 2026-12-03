using AurorisNet.AppBlocks;
using AurorisNet.AppBlocks.Authentication;
using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.InteractiveReports;
using AurorisNet.AppBlocks.Documents;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.Hosting;
using InteractiveReport.AspNetCore;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Web.Common.ApplicationBuilder;
using Umbraco.Cms.Web.Common.Hosting;
using UmbracoAppHost.Authentication;
using IdentityServer.Sso;
using DirectoryAccounts;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.FileProviders;
using AurorisNet.AppBlocks.InteractiveReports.Reports;
using UmbracoAppHost.Reports;
using AurorisNet.AppBlocks.Blocks;
using Microsoft.AspNetCore.Identity;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Persistence.Repositories;
using UmbracoAppHost.Application;
using AurorisNet.AppBlocks.Attachments;
using AurorisNet.AppBlocks.DataSources;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;
using uSync.BackOffice;
using uSync.BackOffice.Configuration;
using UmbracoAppHost.PeoplePicker;
using AurorisNet.AppBlocks.AccountPickers;
using AurorisNet.AppBlocks.Setup;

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
                .AddUmbracoAppHost(builder.Configuration, configureConnections)
                .Build();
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
    /// Adds the shared services: single sign-on and the account policy, accounts created from the
    /// directory, Interactive Reports with Umbraco-backed authorization and the built-in audit
    /// reports, configured accounts, the older setting names of break-glass access, virtual-path
    /// hosting, and each language's configured fallback for pages and values missing in its culture.
    /// On first boot the working uSync folder receives the library's export, then the host's own export
    /// from <c>UmbracoAppHost:HostExport</c>.
    /// Call it after <c>AddComposers()</c> so account provisioning runs after uSync's startup import.
    /// </summary>
    /// <param name="configureConnections">Registers the site's own connections, for example an application database.</param>
    public static IUmbracoBuilder AddUmbracoAppHost(
        this IUmbracoBuilder builder,
        IConfiguration configuration,
        Action<AppBlocksBuilder>? configureConnections = null)
    {
        SiteHosting.ApplyVirtualPath(configuration);
        builder.Services.AddAppHostStartupCheck<UmbracoStartupCheck>();
        builder.Services.TryAddSingleton<ReinstallUpgrade>();
        var managed = builder.Services.Any(s => s.ServiceType == typeof(AppHostInstance));
        if (managed) builder.Services.TryAddScoped<ReinstallDatabase>();
        builder.Services.TryAddSingleton<ReinstallImportMonitor>();
        builder.AddNotificationAsyncHandler<UnattendedInstallNotification, ReinstallNotifications>();
        // Application registrations can precede AppHost. Restore groups with their original
        // keys before any application handler can create a group of the same name.
        builder.Services.Insert(0, ServiceDescriptor.Transient<
            Umbraco.Cms.Core.Events.INotificationAsyncHandler<uSyncImportStartingNotification>, ReinstallNotifications>());
        builder.AddNotificationAsyncHandler<uSyncImportCompletedNotification, ReinstallNotifications>();
        SharedViews.Configure(builder.Services);
        BlockPreviews.Configure(builder.Services);
        builder.AddNotificationHandler<UmbracoApplicationStartedNotification, BlockPreviews.BlockPreviewPluginAliases>();
        // Umbraco initializes publication state before uSync imports, so installation needs a
        // default language. Further languages and their settings come from the saved export.
        builder.Services.Configure<InstallDefaultDataSettings>(Umbraco.Cms.Core.Constants.Configuration.NamedOptions.InstallDefaultData.Languages,
            settings =>
            {
                if (configuration.GetSection("Umbraco:CMS:InstallDefaultData:Languages").Exists()) return;
                settings.InstallData = InstallDefaultDataOption.Values;
                settings.Values = new HashSet<string> { "en" };
            });
        builder.Services.AddOptions<uSyncSettings>().Configure<IWebHostEnvironment, ILoggerFactory, IEnumerable<ThemeLibrary>>((settings, environment, loggers, libraries) =>
        {
            settings.ImportOnFirstBoot = configuration.GetValue("uSync:Settings:ImportOnFirstBoot", true);
            settings.FirstBootGroup = configuration["uSync:Settings:FirstBootGroup"] ?? "All";
            var working = Path.GetFullPath(settings.RootFolder, environment.ContentRootPath);
            if (!managed) USyncFiles.EnsureWorkingCopy(working,
                USyncFiles.HostExport(configuration, environment.ContentRootPath, working), loggers.CreateLogger(typeof(USyncFiles)), libraries);
            SharedViews.EnsureTemplates(environment, loggers.CreateLogger(typeof(SharedViews)), libraries);
        });
        builder.Services.AddControllersWithViews()
            .AddApplicationPart(typeof(Umbraco.Cms.Web.Common.Controllers.RenderController).Assembly)
            .AddApplicationPart(typeof(UmbracoAppHostExtensions).Assembly);
        builder.Services.AddScoped<ReportAccessPolicy>();
        // Backoffice report management checks editors' permissions. The published website uses the member session.
        builder.Services.PostConfigure<WebsiteIdentityOptions>(options => options.IncludeBackOfficeUsers = false);
        builder.Services.TryAddScoped<EditorPageAdmission>();
        builder.Services.TryAddScoped<IProtectedPageAdmission>(services => services.GetRequiredService<EditorPageAdmission>());
        if (builder.Services.Any(service => service.ServiceType == typeof(IPublicAccessChecker) && !service.IsKeyedService))
            Decorate<IPublicAccessChecker>(builder.Services, (inner, services) =>
                new AppHostPublicAccessChecker(inner,
                    services.GetRequiredService<IHttpContextAccessor>(),
                    services.GetRequiredService<IPublicAccessService>(),
                    services.GetRequiredService<IContentService>(),
                    services.GetRequiredService<IOptions<ProtectedPageAdmissionOptions>>()));
        builder.Services.Replace(ServiceDescriptor.Scoped<IReportAccessPolicy>(services => services.GetRequiredService<ReportAccessPolicy>()));
        builder.Services.AddScoped<BackOfficeMemberProvisioning>();
        builder.Services.AddScoped<IUserValidator<BackOfficeIdentityUser>, BackOfficeMemberProvisioning>();
        Decorate<IUserRepository>(builder.Services, (users, services) =>
            new MemberProvisioningUserRepository(users, services.GetRequiredService<IServiceScopeFactory>()));
        builder.AddNotificationHandler<UnattendedInstallNotification, InstalledAdministratorMember>();
        builder.AddNotificationHandler<DatabaseSchemaAndDataCreatedNotification, InstalledAdministratorMember>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, InstalledAdministratorMember>();
        builder.Services.Configure<ReportAccountSettings>(configuration.GetSection(ReportAccountSettings.SectionName));
        // Who is signed in, for the views and the application pages, and AppBlocks' access rule for those pages.
        builder.Services.AddScoped<SiteVisitor>();
        builder.Services.AddScoped<ApplicationAccessPolicy>();
        builder.Services.TryAddScoped<IMemberSidResolver, WindowsMemberSidResolver>();
        builder.Services.TryAddScoped<ApplicationPages>();
        // The embedded identity server keeps its keys where this host always has: keys/identity-server under the
        // instance data folder, not the package's own default under App_Data.
        builder.Services.AddOptions<EmbeddedIdentityServerSettings>().PostConfigure<IWebHostEnvironment>((settings, environment) =>
        {
            if (!string.IsNullOrWhiteSpace(settings.DataPath)) return;
            var dataRoot = configuration["UmbracoAppHost:DataRoot"] ?? Path.Combine(environment.ContentRootPath, "App_Data", "UmbracoAppHost");
            settings.DataPath = Path.Combine(dataRoot, "keys", "identity-server");
        });
        var attachmentsConfigured = !string.IsNullOrWhiteSpace(configuration["Attachments:Connection"]);
        var savedReportsConfigured = !string.IsNullOrWhiteSpace(configuration["InteractiveReport:SavedReports:Connection"])
            || !string.IsNullOrWhiteSpace(configuration["InteractiveReport:SavedReports:DataSource"]);
        builder
            // Before the package's configured accounts, so a configured backoffice user can join this group on the first run.
            .AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, ReportAdministratorsGroup>()
            .AddSingleSignOn(configuration)
            // The Add from directory package's composer also calls this; a second call does nothing.
            .AddAccountDirectory()
            .AddAppBlocksInteractiveReports()
            // After the companion, so a report seed that a callback configures comes after Interactive Reports' own configuration.
            .AddAppBlocks(appBlocks =>
            {
                // The two definitions the saved export keeps its own version of stay as the export imports them.
                appBlocks.SiteOwnsDefinition([.. AppBlocksDefinitions.HostOwned.Keys]);
                appBlocks.AllowInBlockGrid("Website: Page blocks", MemberSignInBlock.BlockAlias, "Page blocks");
                appBlocks.AllowInBlockGrid("Application: Application blocks", MemberSignInBlock.BlockAlias, "Page blocks");
                appBlocks.AllowInBlockGrid("Website: Page blocks", ChildPageLinksBlock.BlockAlias, "Page blocks");
                appBlocks.AllowInBlockGrid("Application: Application blocks", ChildPageLinksBlock.BlockAlias, "Page blocks");
                configureConnections?.Invoke(appBlocks);
            })
            // The configured groups exist before uSync's first-boot import resolves the export's group pickers.
            .AddNotificationAsyncHandler<uSyncImportStartingNotification, ConfiguredGroupsBeforeImport>()
            // AppBlocks' definitions exist before uSync imports what uses them, and only AppBlocks changes them.
            .AddNotificationAsyncHandler<uSyncImportStartingNotification, AppBlocksDefinitionImport>()
            .AddNotificationAsyncHandler<uSyncImportingItemNotification, AppBlocksDefinitionImport>()
            // Run application installers after uSync has imported the combined first-boot folder.
            .AddNotificationAsyncHandler<UmbracoApplicationStartingNotification, SiteDefinitions>();

        // When a host registers exactly one application database, store attachments and saved report views there
        // unless appsettings explicitly chooses another connection.
        builder.Services.AddOptions<AttachmentSettings>().PostConfigure<AppBlocksBuilder, ConnectionCatalog>((options, appBlocks, catalog) =>
        {
            if (!attachmentsConfigured)
                options.Connection = SingleApplicationDatabase(appBlocks, catalog) ?? ConnectionCatalog.AttachmentsConnection;
        });
        builder.Services.AddOptions<InteractiveReportOptions>().PostConfigure<AppBlocksBuilder, ConnectionCatalog>((options, appBlocks, catalog) =>
        {
            if (!savedReportsConfigured)
                options.SavedReports.Connection = SingleApplicationDatabase(appBlocks, catalog) ?? "ReportsDb";
        });
        if (builder.Services.Any(service => service.ServiceType == typeof(IDataSourceUserResolver) && !service.IsKeyedService))
            Decorate<IDataSourceUserResolver>(builder.Services, (inner, services) =>
                new VerifiedSidDataSourceUserResolver(inner, services.GetRequiredService<IMemberSidResolver>()));

        builder.Services.AddSingleton<AppBlocksDefinitions>();
        builder.Services.AddSingleton(new PackageDefinitions(typeof(PeoplePickerBlock).Assembly));
        builder.Services.AddSingleton<IAppBlockPlugin>(services => new PeoplePickerBlock(services.GetRequiredService<IConfiguration>()["Directory:UserRoot"] ?? ""));
        builder.Services.AddSingleton<IAppBlockPlugin, MemberSignInBlock>();
        builder.Services.AddSingleton<IAppBlockPlugin, ChildPageLinksBlock>();
        builder.Services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        builder.Services.TryAddSingleton<IPeoplePickerDirectory, PeoplePickerDirectory>();
        builder.Services.AddSingleton<PeoplePickerCache>();
        builder.Services.AddScoped<PeoplePickerService>();
        builder.Services.AddKeyedScoped<IAccountPickerProvider>(PeoplePickerBlock.AliasName, (services, _) => services.GetRequiredService<PeoplePickerService>());
        AddDirectoryAccountSettings(builder.Services, configuration);

        builder.AddAppBlocksDocuments();
        builder.Services.Replace(ServiceDescriptor.Scoped<IDocumentPresentationProvider, AppHostDocumentPresentation>());
        builder.Services.AddSingleton<SiteThemeCatalog>();
        builder.Services.TryAddScoped<Website.PageDestination>();
        // The authored menu with its visitor tokens replaced, once per request.
        builder.Services.AddScoped<Website.SiteMenu>();
        builder.Services.AddSingleton<Website.NavigationUpdates>();
        builder.AddNotificationHandler<ContentCacheRefresherNotification, Website.NavigationRefresh>();
        builder.AddNotificationHandler<PublicAccessCacheRefresherNotification, Website.NavigationRefresh>();
        builder.AddNotificationAsyncHandler<RoutingRequestNotification, Website.WebsiteTemplateInheritance>();
        AddCultureFallback(builder);

        builder.Services.Configure<InstallationCookiesOptions>(options =>
            options.AdditionalCookieNames.Add(MemberSignOut.Cookie));
        // Use separate usernames for local login, including hosts using the IUmbracoBuilder entry point.
        builder.Services.Configure<SecuritySettings>(security =>
            security.UsernameIsEmail = configuration.GetValue("Umbraco:CMS:Security:UsernameIsEmail", false));

        // Older sites can still configure administrator recovery through the UmbracoAppHost keys.
        builder.AddBreakGlassCompatibility(configuration);
        return builder;
    }

    private static string? SingleApplicationDatabase(AppBlocksBuilder appBlocks, ConnectionCatalog catalog)
    {
        var databases = appBlocks.ConnectionNames.Where(catalog.IsApplicationDatabase).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return databases.Length == 1 ? databases[0] : null;
    }

    /// <summary>
    /// A culture whose language falls back to another serves that language's pages and values where its own are
    /// missing: under the culture's URLs, in its navigation and in property reads. See <see cref="Website.CultureFallback"/>.
    /// </summary>
    private static void AddCultureFallback(IUmbracoBuilder builder)
    {
        if (builder.Services.Any(service => service.ServiceType == typeof(Website.CultureFallback))) return;
        // The value fallback depends on the language settings alone: Umbraco's content cache needs it to build content.
        builder.Services.AddSingleton<Website.LanguageFallbacks>();
        builder.Services.AddSingleton<Website.CultureFallback>();
        builder.AddNotificationHandler<LanguageCacheRefresherNotification, Website.LanguageFallbacksRefresh>();
        Decorate<Umbraco.Cms.Core.Models.PublishedContent.IPublishedValueFallback>(builder.Services, (native, services) =>
            new Website.CultureValueFallback(native, services.GetRequiredService<Website.LanguageFallbacks>()));
        Decorate<Umbraco.Cms.Core.Services.Navigation.IPublishedContentStatusFilteringService>(builder.Services, (native, services) =>
            new Website.CultureFallbackStatusFilter(native, services.GetRequiredService<Website.CultureFallback>(),
                services.GetRequiredService<Umbraco.Cms.Core.Services.IPreviewService>(),
                services.GetRequiredService<Umbraco.Cms.Core.PublishedCache.IPublishedContentCache>()));
        builder.UrlProviders().InsertBefore<Umbraco.Cms.Core.Routing.DefaultUrlProvider, Website.CultureFallbackUrlProvider>();
        builder.ContentFinders().InsertAfter<Umbraco.Cms.Core.Routing.ContentFinderByUrl, Website.CultureFallbackContentFinder>();
    }

    /// <summary>Wraps the last registration of <typeparamref name="T"/>, keeping its lifetime.</summary>
    private static void Decorate<T>(IServiceCollection services, Func<T, IServiceProvider, T> decorate) where T : class
    {
        var registration = services.Last(service => service.ServiceType == typeof(T) && !service.IsKeyedService);
        services.Remove(registration);
        services.Add(ServiceDescriptor.Describe(typeof(T), provider =>
        {
            var native = registration.ImplementationInstance ?? registration.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, registration.ImplementationType!);
            return decorate((T)native, provider);
        }, registration.Lifetime));
    }

    /// <summary>
    /// Feeds the Add from directory package from this host's settings. The package reads the <c>Directory</c> section;
    /// this host's sites configure the identity server, its scheme names and the member type in <c>IdentityServer</c>
    /// and <c>Accounts</c>. Each value maps only when the <c>Directory</c> section leaves it unset, so a site can still
    /// set it there. Also registers this host's retirement and sign-in rules for the dialog.
    /// </summary>
    internal static void AddDirectoryAccountSettings(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<AccountDirectorySettings>()
            .PostConfigure<IOptions<IdentityServerSettings>, IOptions<AccountsSettings>>((directory, identityServer, accounts) =>
            {
                var section = configuration.GetSection(AccountDirectorySettings.SectionName);
                var server = identityServer.Value;
                if (section[nameof(AccountDirectorySettings.IdentityServerAuthority)] is null)
                    directory.IdentityServerAuthority = server.Authority;
                if (section[nameof(AccountDirectorySettings.IdentityServerApiKey)] is null)
                    directory.IdentityServerApiKey = server.DirectoryApiKey;
                if (section[nameof(AccountDirectorySettings.IdentityServerAcceptAnyServerCertificate)] is null)
                    directory.IdentityServerAcceptAnyServerCertificate = server.AcceptAnyServerCertificate;
                if (section[nameof(AccountDirectorySettings.BackOfficeLoginProvider)] is null)
                    directory.BackOfficeLoginProvider = server.BackOfficeScheme;
                if (section[nameof(AccountDirectorySettings.MemberLoginProvider)] is null)
                    directory.MemberLoginProvider = server.MemberScheme;
                if (section[nameof(AccountDirectorySettings.MemberTypeAlias)] is null)
                    directory.MemberTypeAlias = accounts.Value.MemberTypeAlias;
            });
        // AddSingleton, not TryAdd: the package adds its defaults with TryAdd, and the last registration wins.
        services.AddSingleton<IRetiredAccountPolicy, AppHostRetiredAccountPolicy>();
        services.AddSingleton<ISignInLinkPolicy, AppHostSignInLinkPolicy>();
    }

    /// <summary>
    /// Boots Umbraco and builds the pipeline: the virtual path base, the workarounds in
    /// <c>Overrides/</c>, the backoffice and website middleware with report authentication, and the
    /// report endpoints under <c>/api/reports</c> and <c>/api/download</c>, and the form, paper report and
    /// attachment endpoints. Call it after
    /// <c>Build()</c> and before <c>RunAsync()</c>. The two callbacks add a site's own middleware
    /// and endpoints inside Umbraco's pipeline.
    /// </summary>
    public static async Task<WebApplication> UseUmbracoAppHostAsync(
        this WebApplication app,
        Action<IUmbracoApplicationBuilderContext>? configureMiddleware = null,
        Action<IUmbracoEndpointBuilderContext>? configureEndpoints = null)
    {
        var instance = app.Services.GetService<AppHostInstance>();
        if (instance is not null)
            app.Logger.LogInformation("Site data: {DataRoot}. Initial administrator credentials: {SettingsPath}",
                instance.Root, instance.SettingsPath);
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
        if (instance is not null)
        {
            // uSync's native merge trackers construct Umbraco serializers. BootUmbracoAsync
            // normally sets this provider after our pre-boot inspection has already run.
            Umbraco.Cms.Core.DependencyInjection.StaticServiceProvider.Instance = app.Services;
            var upgrade = app.Services.GetRequiredService<ReinstallUpgrade>();
            await upgrade.PrepareAsync(instance, app.Lifetime.ApplicationStopping);
            app.Use(async (context, next) =>
            {
                if (!upgrade.Closed) { await next(context); return; }
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                context.Response.Headers.CacheControl = "no-store";
                if (context.RequestServices.GetRequiredService<Umbraco.Cms.Core.Services.IRuntimeState>().Level == Umbraco.Cms.Core.RuntimeLevel.BootFailed)
                {
                    await context.Response.WriteAsync("This site's upgrade failed. The site log has the details.");
                    return;
                }
                context.Response.Headers.RetryAfter = "60";
                await context.Response.WriteAsync("This site is being upgraded. Please try again shortly.");
            });
        }
        await app.BootUmbracoAsync();

        if (app.Configuration.GetValue<bool>("UmbracoAppHost:RedirectToHttps"))
            app.UseHttpsRedirection();

        app.UseUmbraco()
            .WithMiddleware(u =>
            {
                u.UseBackOffice();
                u.UseWebsite();
                configureMiddleware?.Invoke(u);
            })
            .WithEndpoints(u =>
            {
                u.UseBackOfficeEndpoints();
                u.UseWebsiteEndpoints();
                configureEndpoints?.Invoke(u);
            });

        return app;
    }

    /// <summary><see cref="UseUmbracoAppHostAsync"/> with <typeparamref name="THost"/>'s middleware and endpoints.</summary>
    public static Task<WebApplication> UseUmbracoAppHostAsync<THost>(this WebApplication app) where THost : IUmbracoAppHost
        => app.UseUmbracoAppHostAsync(THost.ConfigureMiddleware, THost.ConfigureEndpoints);
}
