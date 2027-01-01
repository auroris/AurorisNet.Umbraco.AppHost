using System.Data.Common;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Routing;
using Umbraco.Cms.Core.Services;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// <c>/healthz</c> for a monitor or a load balancer: 200 and <c>Healthy</c> when Umbraco serves pages and its database answers,
/// and 503 otherwise. It is open to everyone, so it says nothing more, and it asks the database at most once every ten
/// seconds however often it is called. <c>UmbracoAppHost:HealthPath</c> moves it, and an empty value removes it.
/// </summary>
internal sealed class SiteHealthEndpoint(IRuntimeState runtime, IContentRoutingReadiness content, IOptionsMonitor<ConnectionStrings> database, TimeProvider clock, ILogger<SiteHealthEndpoint> logger)
{
    internal const string PathSetting = "UmbracoAppHost:HealthPath", DefaultPath = "/healthz";
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim gate = new(1, 1);
    private (DateTimeOffset Until, bool Healthy) last;

    internal static void Map(IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        var path = configuration[PathSetting] ?? DefaultPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        endpoints.MapMethods("/" + path.Trim().Trim('/'), ["GET", "HEAD"], async (HttpContext context, SiteHealthEndpoint health) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return await health.IsHealthyAsync(context.RequestAborted)
                ? Results.Text("Healthy") : Results.Text("Unhealthy", statusCode: StatusCodes.Status503ServiceUnavailable);
        }).AllowAnonymous();
    }

    internal async Task<bool> IsHealthyAsync(CancellationToken ct)
    {
        // Umbraco answers every page with 503 until it has read the published content.
        if (runtime.Level != RuntimeLevel.Run || !content.IsReady) return false;
        await gate.WaitAsync(ct);
        try
        {
            if (clock.GetUtcNow() < last.Until) return last.Healthy;
            var healthy = await AnswersAsync();
            last = (clock.GetUtcNow() + Lifetime, healthy);
            return healthy;
        }
        finally { gate.Release(); }
    }

    // A caller that gives up must not decide what the next one is told.
    private async Task<bool> AnswersAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await using var db = await new ReinstallDatabase(database).OpenAsync(timeout.Token);
            if (db is null) return false;
            await using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM umbracoLanguage";
            return Convert.ToInt32(await command.ExecuteScalarAsync(timeout.Token)) > 0;
        }
        catch (Exception error) when (error is DbException or OperationCanceledException or InvalidOperationException)
        {
            logger.LogError(error, "The health check could not read the CMS database");
            return false;
        }
    }
}
