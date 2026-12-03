using Asp.Versioning;
using AurorisNet.AppBlocks.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Management.Controllers;
using Umbraco.Cms.Api.Management.Routing;
using Umbraco.Cms.Web.Common.Authorization;

namespace UmbracoAppHost.Hosting;

[ApiVersion("1.0")]
[VersionedApiBackOfficeRoute("apphost")]
[ApiExplorerSettings(GroupName = "UmbracoAppHost")]
[Authorize(Policy = AuthorizationPolicies.SectionAccessSettings)]
[Authorize(Policy = AppBlocksAuthorization.AdministratorPolicy)]
public sealed class AppHostStatusController(IServiceProvider services) : ManagementApiControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> GetStatus(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        return Ok(await AppHostSiteStatus.CollectAsync(services, ct));
    }
}
