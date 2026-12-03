using Microsoft.Extensions.DependencyInjection.Extensions;

namespace UmbracoAppHost;

/// <summary>An operational posture alert surfaced in the AppHost health check, Site Status dashboard, and optionally the Welcome banner.</summary>
public sealed record AppHostAlert(
    string Severity,
    string Code,
    string Title,
    string Detail,
    bool HighlightOnWelcome = false);

/// <summary>A live dependency probe result reported in the AppHost Operational posture health check.</summary>
public sealed record AppHostProbeResult(string Severity, string Label, string Detail);

/// <summary>Collects operational posture alerts and optional live dependency checks contributed by core, plugins and hosts.</summary>
public sealed class AppHostPostureReport(bool includeNetworkProbes = false)
{
    private readonly List<AppHostAlert> alerts = [];
    private readonly List<AppHostProbeResult> probes = [];

    /// <summary>True when running the full Health Check; false when rendering fast status dashboards.</summary>
    public bool IncludeNetworkProbes { get; } = includeNetworkProbes;

    public IReadOnlyList<AppHostAlert> Alerts => alerts;
    public IReadOnlyList<AppHostProbeResult> Probes => probes;

    public void AddAlert(string severity, string code, string title, string detail, bool highlightOnWelcome = false)
    {
        var alert = new AppHostAlert(severity, code, title, detail, highlightOnWelcome);
        if (!alerts.Any(existing => string.Equals(existing.Code, code, StringComparison.OrdinalIgnoreCase)))
            alerts.Add(alert);
    }

    public void AddProbeResult(string severity, string label, string detail)
        => probes.Add(new AppHostProbeResult(severity, label, detail));
}

/// <summary>Contributes plugin- or host-owned operational posture checks to AppHost's health check and Site Status dashboard.</summary>
public interface IAppHostPostureCheck
{
    Task CheckAsync(AppHostPostureReport report, CancellationToken cancellationToken);
}

public static class AppHostPostureCheckExtensions
{
    public static IServiceCollection AddAppHostPostureCheck<TCheck>(this IServiceCollection services)
        where TCheck : class, IAppHostPostureCheck
    {
        services.TryAddScoped<TCheck>();
        return services.AddSingleton(new PostureCheckRegistration(typeof(TCheck)));
    }
}

internal sealed record PostureCheckRegistration(Type CheckType);
