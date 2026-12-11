using AurorisNet.AppBlocks;
using AurorisNet.AppBlocks.Authentication;
using AurorisNet.AppBlocks.Blocks;
using AurorisNet.AppBlocks.DataSources;
using AurorisNet.Umbraco.ApplicationVirtualPathFix.Hosting;
using DirectoryAccounts;
using IdentityServer.Sso;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Persistence.Repositories;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;
using uSync.BackOffice;

[assembly: DisableComposer(typeof(DirectoryAccountsComposer))]
[assembly: DisableComposer(typeof(BreakGlass.BreakGlassComposer))]

namespace UmbracoAppHost.Authentication;

/// <summary>Registers the site's account lifecycle, admission policy and member sign-in feature.</summary>
[ComposeAfter(typeof(AppBlocksComposer))]
[AppHostCompanion(typeof(DirectoryAccountsComposer), "DirectoryAccounts", "Directory Accounts", RegisteredService = typeof(DirectoryAccountService))]
[AppHostCompanion(typeof(BreakGlass.BreakGlassComposer), RegisteredService = typeof(BreakGlass.ConfiguredAdminPassword))]
[AppHostPackageManifest("AppHost.Authentication")]
[AppHostCompanion(typeof(SsoProviderCatalog), RegisteredService = typeof(SsoProviderCatalog))]
public sealed class AuthenticationPlugin : IComposer, IAppHostPlugin
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddAppHostPlugin(this);
        if (!builder.Services.Any(service => service.ServiceType == typeof(BreakGlass.ConfiguredAdminPassword)))
            new BreakGlass.BreakGlassComposer().Compose(builder);
        // The installed administrator establishes its configured member groups before SSO seeds other users.
        builder.AddNotificationHandler<UnattendedInstallNotification, InstalledAdministratorMember>();
        builder.AddNotificationHandler<DatabaseSchemaAndDataCreatedNotification, InstalledAdministratorMember>();
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, InstalledAdministratorMember>();
        var services = builder.Services;
        AddDirectoryAccountSettings(services);
        builder.AddSingleSignOn(builder.Config).AddAccountDirectory();
        builder.AddNotificationAsyncHandler<uSyncImportStartingNotification, ConfiguredGroupsBeforeImport>();
        services.AddSingleton<IAppBlockPlugin, MemberSignInBlock>();
        services.AddSingleton(new PageGridBlock(MemberSignInBlock.BlockAlias));
        services.PostConfigure<WebsiteIdentityOptions>(options => options.IncludeBackOfficeUsers = false);
        services.TryAddScoped<EditorPageAdmission>();
        services.TryAddScoped<IProtectedPageAdmission>(provider => provider.GetRequiredService<EditorPageAdmission>());
    }

    public void ConfigureServices(IUmbracoBuilder builder, IConfiguration configuration)
    {
        var services = builder.Services;
        services.AddControllersWithViews().AddApplicationPart(typeof(ApplicationAccountController).Assembly);
        services.AddScoped<SiteVisitor>();
        services.AddScoped<IPageVisitor>(provider => provider.GetRequiredService<SiteVisitor>());
        services.TryAddScoped<ApplicationAccessPolicy>();
        services.TryAddScoped<IMemberSidResolver, WindowsMemberSidResolver>();
        services.TryAddScoped<IMemberBackOfficeLink, MemberBackOfficeLink>();

        if (services.Any(service => service.ServiceType == typeof(IPublicAccessChecker) && !service.IsKeyedService))
            AppHostServices.Decorate<IPublicAccessChecker>(services, (inner, provider) =>
                new AppHostPublicAccessChecker(inner,
                    provider.GetRequiredService<IHttpContextAccessor>(),
                    provider.GetRequiredService<IPublicAccessService>(),
                    provider.GetRequiredService<IContentService>(),
                    provider.GetRequiredService<IOptions<ProtectedPageAdmissionOptions>>()));
        if (services.Any(service => service.ServiceType == typeof(IDataSourceUserResolver) && !service.IsKeyedService))
            AppHostServices.Decorate<IDataSourceUserResolver>(services, (inner, provider) =>
                new VerifiedSidDataSourceUserResolver(inner, provider.GetRequiredService<IMemberSidResolver>()));

        services.AddScoped<BackOfficeMemberProvisioning>();
        services.AddScoped<IProvisionedMember>(provider => provider.GetRequiredService<BackOfficeMemberProvisioning>());
        services.AddScoped<IUserValidator<BackOfficeIdentityUser>, BackOfficeMemberProvisioning>();
        AppHostServices.Decorate<IUserRepository>(services, (users, provider) =>
            new MemberProvisioningUserRepository(users, provider.GetRequiredService<IServiceScopeFactory>()));
        services.AddOptions<EmbeddedIdentityServerSettings>().PostConfigure<IWebHostEnvironment>((settings, environment) =>
        {
            if (!string.IsNullOrWhiteSpace(settings.DataPath)) return;
            var root = configuration["UmbracoAppHost:DataRoot"] ?? Path.Combine(environment.ContentRootPath, "App_Data", "UmbracoAppHost");
            settings.DataPath = Path.Combine(root, "keys", "identity-server");
        });
        services.Configure<InstallationCookiesOptions>(options => options.AdditionalCookieNames.Add(MemberSignOut.Cookie));
        services.Configure<SecuritySettings>(security =>
            security.UsernameIsEmail = configuration.GetValue("Umbraco:CMS:Security:UsernameIsEmail", false));
        builder.AddBreakGlassCompatibility(configuration);
        services.AddAppHostPostureCheck<AuthenticationPostureCheck>();
    }

    internal static void AddDirectoryAccountSettings(IServiceCollection services)
    {
        // Directory-specific configuration and code both apply after these SSO-derived defaults,
        // including a host's explicit empty API key or false certificate option.
        services.Insert(0, ServiceDescriptor.Transient<IConfigureOptions<AccountDirectorySettings>, DirectoryDefaults>());
        services.TryAddSingleton<IRetiredAccountPolicy, AppHostRetiredAccountPolicy>();
        services.TryAddSingleton<ISignInLinkPolicy, AppHostSignInLinkPolicy>();
    }

    private sealed class DirectoryDefaults(IOptions<IdentityServerSettings> identity, IOptions<AccountsSettings> accounts)
        : IConfigureOptions<AccountDirectorySettings>
    {
        public void Configure(AccountDirectorySettings directory)
        {
            var server = identity.Value;
            directory.IdentityServerAuthority = server.Authority;
            directory.IdentityServerApiKey = server.DirectoryApiKey;
            directory.IdentityServerAcceptAnyServerCertificate = server.AcceptAnyServerCertificate;
            directory.BackOfficeLoginProvider = server.BackOfficeScheme;
            directory.MemberLoginProvider = server.MemberScheme;
            directory.MemberTypeAlias = accounts.Value.MemberTypeAlias;
        }
    }
}
