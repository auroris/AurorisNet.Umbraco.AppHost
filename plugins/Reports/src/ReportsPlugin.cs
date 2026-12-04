using System.Text.Json;
using AurorisNet.AppBlocks;
using AurorisNet.AppBlocks.Connections;
using AurorisNet.AppBlocks.InteractiveReports.Blocks;
using AurorisNet.AppBlocks.InteractiveReports.DataSources;
using AurorisNet.AppBlocks.InteractiveReports.Reports;
using AurorisNet.AppBlocks.InteractiveReportsFormComponent;
using InteractiveReport.AspNetCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Notifications;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;

[assembly: DisableComposer(typeof(InteractiveReportsComposer))]
[assembly: DisableComposer(typeof(InteractiveReportsFormComponentComposer))]
[assembly: DisableComposer(typeof(AurorisNet.AppBlocks.GroupPickerDataTypeComponent.GroupPickerDataTypeComponentComposer))]

namespace UmbracoAppHost.Reports;

/// <summary>Installs report definitions, access rules and the backoffice report administrator group.</summary>
// Authentication configures SSO after the AppBlocks composer. The group must exist before SSO seeds its users.
[ComposeBefore(typeof(AppBlocksComposer))]
[AppHostPackageManifest("BackOfficeExperience")]
[AppHostCompanion(typeof(InteractiveReportsComposer), "AppBlocks.InteractiveReports", RegisteredService = typeof(PublishedReportCatalog))]
[AppHostCompanion(typeof(InteractiveReportsFormComponentComposer), "AppBlocks.InteractiveReportsFormComponent", RegisteredService = typeof(PublishedReportCatalog))]
[AppHostCompanion(typeof(AurorisNet.AppBlocks.GroupPickerDataTypeComponent.GroupPickerDataTypeComponentComposer), "AppBlocks.GroupPickerDataTypeComponent", RegisteredService = typeof(PublishedReportCatalog))]
public sealed class ReportsPlugin : IComposer, IAppHostPlugin
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddAppHostPlugin(this);
        builder.Services.AddSingleton(new PageGridBlock(ReportBlocks.Alias)
        {
            GridConfiguration = JsonSerializer.SerializeToElement(new
            {
                label = "Interactive Report",
                columnSpanOptions = new[] { new { columnSpan = 12 }, new { columnSpan = 6 } },
                areas = Array.Empty<object>(),
                areaGridColumns = 12,
            }),
        });
        builder.Services.AddSingleton(new PageCardLabel("reportPage", "Report"));
        builder.AddNotificationAsyncHandler<UmbracoApplicationStartedNotification, ReportAdministratorsGroup>();
        builder.Services.AddSingleton(new SiteOwnedDefinition(
            Guid.Parse("d37dd9c4-23b9-4299-ae83-5bf6a943a842"), "ContentTypes/paperreport.config"));
        builder.Services.AddScoped<ReportAccessPolicy>();
        builder.Services.Replace(ServiceDescriptor.Scoped<IReportAccessPolicy>(services => services.GetRequiredService<ReportAccessPolicy>()));
        builder.AddInteractiveReportsFormComponent();
    }

    public void ConfigureServices(IUmbracoBuilder builder, IConfiguration configuration)
    {
        builder.Services.Configure<ReportAccountSettings>(configuration.GetSection(ReportAccountSettings.SectionName));
        // Read the effective host options after binding and Configure callbacks, before the companion
        // supplies its own AppBlocksDb fallback. The companion may already have been added by the host.
        builder.Services.Insert(0, ServiceDescriptor.Singleton<IPostConfigureOptions<InteractiveReportOptions>>(services =>
            new PostConfigureOptions<InteractiveReportOptions>(Options.DefaultName, options =>
            {
                if (string.IsNullOrWhiteSpace(options.SavedReports.Connection) && string.IsNullOrWhiteSpace(options.SavedReports.DataSource))
                    options.SavedReports.Connection = AppHostServices.SingleApplicationDatabase(
                        services.GetRequiredService<AppBlocksBuilder>(), services.GetRequiredService<ConnectionCatalog>()) ?? "ReportsDb";
            })));
    }
}
