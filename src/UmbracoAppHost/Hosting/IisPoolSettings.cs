using System.Xml;
using System.Xml.Linq;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// The application pool settings that decide whether IIS lets the site rest. Scheduled publishing and every other
/// background job stop with the worker. IIS gives each worker a copy of its own configuration, which it may read.
/// </summary>
internal static class IisPoolSettings
{
    internal const string ConfigurationVariable = "APP_POOL_CONFIG", PoolVariable = "APP_POOL_ID";

    internal static void AddAlerts(AppHostPostureReport report)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable(ConfigurationVariable) is not { Length: > 0 } file
            || Environment.GetEnvironmentVariable(PoolVariable) is not { Length: > 0 } pool) return;
        try { AddAlerts(report, XDocument.Load(file), pool, AppContext.BaseDirectory); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or XmlException) { }
    }

    internal static void AddAlerts(AppHostPostureReport report, XDocument configuration, string pool, string applicationRoot)
    {
        if (configuration.Root?.Element("system.applicationHost") is not { } host || host.Element("applicationPools") is not { } pools
            || pools.Elements("add").FirstOrDefault(e => Is((string?)e.Attribute("name"), pool)) is not { } own) return;
        string Setting(string[] path, string attribute, string fallback)
            => new[] { own, pools.Element("applicationPoolDefaults") }
                .Select(start => (string?)path.Aggregate(start, (element, name) => element?.Element(name))?.Attribute(attribute))
                .FirstOrDefault(value => value is not null) ?? fallback;

        var reasons = new List<string>();
        if (!Is(Setting([], "startMode", "OnDemand"), "AlwaysRunning")) reasons.Add("its start mode is not AlwaysRunning");
        if (TimeSpan.TryParse(Setting(["processModel"], "idleTimeout", "00:20:00"), out var idle) && idle > TimeSpan.Zero)
            reasons.Add($"it stops after {idle.TotalMinutes:0} minutes without a visitor");
        var applications = host.Element("sites")?.Elements("site").SelectMany(site => site.Elements("application").Select(application => (Site: site, Application: application))) ?? [];
        var mounted = applications.FirstOrDefault(entry => entry.Application.Elements("virtualDirectory")
            .Any(folder => (string?)folder.Attribute("path") == "/" && SameFolder((string?)folder.Attribute("physicalPath"), applicationRoot)));
        if (mounted.Application is not null)
        {
            var preload = (string?)mounted.Application.Attribute("preloadEnabled")
                ?? (string?)mounted.Site.Element("applicationDefaults")?.Attribute("preloadEnabled")
                ?? (string?)host.Element("sites")!.Element("applicationDefaults")?.Attribute("preloadEnabled");
            if (!Is(preload, "true")) reasons.Add("the application does not start with it (preloadEnabled is off)");
        }
        if (reasons.Count > 0)
            report.AddAlert("warning", "iis-pool-rests", "IIS can put the site to sleep",
                $"Scheduled publishing and other background work stop while the application pool '{pool}' is stopped: {string.Join("; ", reasons)}. Run setup-iis.ps1 again, or change these settings in IIS Manager.");
    }

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static bool SameFolder(string? configured, string folder)
    {
        if (string.IsNullOrWhiteSpace(configured)) return false;
        try { return Is(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(configured))), Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))); }
        catch (ArgumentException) { return false; }
    }
}
