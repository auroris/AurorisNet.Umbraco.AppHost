using AurorisNet.AppBlocks.Blocks;
using AurorisNet.AppBlocks.DataSources;
using AurorisNet.AppBlocks.Forms;
using Umbraco.Extensions;
using Umbraco.Cms.Core.Services;
using System.Security.Claims;
using AurorisNet.AppBlocks.Setup;
using Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Routing;
using UmbracoAppHost.Application;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;
using UmbracoAppHost.Website;

namespace UmbracoAppHost.Pages;

internal sealed class MemberPageAccess(IEnumerable<ApplicationPageRole> roles, ITemplateService templates,
    IDataSourceUserResolver users) : IPageAccessPolicy
{
    public bool IsRestricted(IPublishedContent page) => roles.Any(role => role.Page == page.Key)
        || string.Equals(page.GetTemplateAlias(templates), ApplicationPages.MemberPageTemplateAlias, StringComparison.OrdinalIgnoreCase);

    public async Task<bool> AllowsAsync(IPublishedContent page, ClaimsPrincipal member, CancellationToken ct)
    {
        var account = await users.ResolveAsync(new FormExecutionContext(member, page.Key, Guid.Empty, ""), ct);
        return account is { IsMember: true } && roles.Any(role => role.Page == page.Key
            && (role.Role.Length == 0 || account.IsInMemberGroup(role.Role)));
    }
}

[AppHostPackageManifest("AppHost.Pages")]
public sealed class PagesPlugin : IComposer, IAppHostPlugin
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddAppHostPlugin(this);
        builder.Services.AddSingleton(new SiteOwnedDefinition(new Guid("97b36051-4abe-e750-6667-9cb7ee6a9a99"), "DataTypes/ApplicationApplicationBlocks.config"));
        builder.Services.AddSingleton<IAppBlockPlugin, ChildPageLinksBlock>();
        builder.Services.AddSingleton(new PageGridBlock(ChildPageLinksBlock.BlockAlias));
        builder.Services.AddSingleton<IAppBlockPlugin, PageLinkCardBlock>();
        // Three cards to a row by default, as a site's link cards usually stand.
        builder.Services.AddSingleton(new PageGridBlock(PageLinkCardBlock.BlockAlias) { ColumnSpan = 4, ColumnSpanOptions = [4, 6, 12] });
    }

    public void ConfigureServices(IUmbracoBuilder builder, IConfiguration configuration)
    {
        builder.Services.AddScoped<IPageAccessPolicy, MemberPageAccess>();
        // Keep the site's grid views and any selected view provider ahead of the native grid defaults.
#pragma warning disable ASPDEPR003
        builder.Services.PostConfigure<MvcRazorRuntimeCompilationOptions>(options =>
            options.FileProviders.Add(new ManifestEmbeddedFileProvider(typeof(PagesPlugin).Assembly, "GridDefaults")));
#pragma warning restore ASPDEPR003
        // Composers have registered the available blocks. Pages owns the two grids and their placement rules.
        var blocks = builder.Services.Select(service => service.ImplementationInstance).OfType<PageGridBlock>().ToArray();
        foreach (var block in blocks)
        {
            var allowance = new BlockGridAllowance("Website: Page blocks", block.ElementType, ColumnSpan: block.ColumnSpan,
                Group: block.FormField ? "Form fields" : "Page blocks", RestrictToGroupAreas: block.FormField, ColumnSpanOptions: block.ColumnSpanOptions)
                { GridConfiguration = block.GridConfiguration };
            builder.Services.AddSingleton(allowance);
            if (!block.FormField)
                builder.Services.AddSingleton(allowance with { DataType = "Application: Application blocks" });
        }
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(AuthoredSignInPageViewComponent).Assembly);
        builder.Services.TryAddSingleton(new SignInComponent(typeof(AuthoredSignInPageViewComponent)));
        builder.Services.TryAddScoped<ApplicationPages>();
        builder.Services.TryAddScoped<PageDestination>();
        builder.Services.AddScoped<SiteMenu>();
        builder.Services.AddScoped<ISiteNavigation>(services => services.GetRequiredService<SiteMenu>());
        builder.Services.AddSingleton<NavigationUpdates>();
        builder.Services.AddScoped<IPagePreparation, PreparePage>();
        NavigationRefresh.Register(builder);
        builder.AddNotificationAsyncHandler<RoutingRequestNotification, WebsiteTemplateInheritance>();
        // A site that registered a finder of its own keeps it.
        if (builder.Services.LastOrDefault(service => service.ServiceType == typeof(IContentLastChanceFinder))?.ImplementationType == typeof(ContentFinderByConfigured404))
            AppHostServices.Decorate<IContentLastChanceFinder>(builder.Services, (configured, services) => ActivatorUtilities.CreateInstance<NotFoundPage>(services, configured));
    }

    private sealed class PreparePage(PageDestination destination, NavigationUpdates updates) : IPagePreparation
    {
        public Task PrepareAsync(IPublishedContent page, HttpContext context, PagePreparation preparation)
        {
            if (destination.Url(page) is { } url) preparation.RedirectTo(url);
            else updates.Register(context);
            return Task.CompletedTask;
        }
    }
}
