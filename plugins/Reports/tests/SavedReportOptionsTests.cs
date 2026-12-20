using AurorisNet.AppBlocks;
using InteractiveReport.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Umbraco.Extensions;
using UmbracoAppHost.Reports;
using UmbracoAppHost.Testing;

namespace UmbracoAppHost.Tests;

/// <summary>Builds an Umbraco service collection, which a site running in another collection must not overlap with.</summary>
[Collection("Reports sites")]
public sealed class SavedReportOptionsTests
{
    [Theory]
    [InlineData("HostStore", null)]
    [InlineData("AppBlocksDb", null)]
    [InlineData(null, "SavedViews")]
    [InlineData(null, null)]
    public void A_host_can_choose_its_saved_report_store_in_code(string? connection, string? dataSource)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Configuration[TestSite.RunnerAssemblyExclusionSetting] = "xunit.";
        var umbraco = builder.CreateUmbracoBuilder().AddBackOffice().AddWebsite();
        umbraco.AddAppBlocksInteractiveReports();
        new ReportsPlugin().ConfigureServices(umbraco, builder.Configuration);
        umbraco.Build();
        builder.Services.Configure<InteractiveReportOptions>(options =>
        {
            options.SavedReports.Connection = connection;
            options.SavedReports.DataSource = dataSource;
        });
        using var provider = builder.Services.BuildServiceProvider();
        var saved = provider.GetRequiredService<IOptions<InteractiveReportOptions>>().Value.SavedReports;
        Assert.Equal(connection ?? (dataSource is null ? "ReportsDb" : null), saved.Connection);
        Assert.Equal(dataSource, saved.DataSource);
    }
}
