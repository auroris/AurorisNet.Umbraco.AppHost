using System.Security.Claims;
using AurorisNet.AppBlocks.InteractiveReports;
using AurorisNet.AppBlocks.InteractiveReports.Blocks;
using InteractiveReport.AspNetCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UmbracoAppHost.Reports;

namespace UmbracoAppHost.Tests;

public sealed class AnonymousReportTests
{
    [Theory]
    [InlineData(false, true, InteractiveReportAction.Query, false)]
    [InlineData(true, true, InteractiveReportAction.Query, true)]
    [InlineData(true, true, InteractiveReportAction.Export, true)]
    [InlineData(true, false, InteractiveReportAction.Query, false)]
    [InlineData(true, true, InteractiveReportAction.CreateSavedReport, false)]
    public async Task Anonymous_access_requires_site_consent_and_a_readable_block_action(
        bool allowAnonymous, bool block, InteractiveReportAction action, bool allowed)
    {
        var policy = new ReportAccessPolicy(null!, Options.Create(new ReportAccountSettings { AllowAnonymousReportBlocks = allowAnonymous }),
            Options.Create(new AppBlocksOptions()), Options.Create(new InteractiveReportOptions()), NullLogger<ReportAccessPolicy>.Instance);
        var request = new InteractiveReportAuthorizationRequest
        {
            User = new ClaimsPrincipal(new ClaimsIdentity()), Action = action, RequestServices = null!,
            Resource = new() { ReportName = block ? ReportBlocks.Name(Guid.NewGuid(), Guid.NewGuid()) : "orders" },
        };
        Assert.Equal(allowed, await policy.AuthorizeAsync(request, TestContext.Current.CancellationToken));
    }
}
