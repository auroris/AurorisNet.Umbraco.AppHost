using System.Reflection;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Umbraco.Cms.Core.Composing;
using Umbraco.Cms.Core.Manifest;
using Umbraco.Cms.Infrastructure.Manifest;

namespace UmbracoAppHost;

/// <summary>Identifies a static Umbraco package manifest owned by this plugin composer.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class AppHostPackageManifestAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

/// <summary>Identifies controllers and static manifests a companion contributes with the plugin.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class AppHostCompanionAttribute(Type marker, params string[] manifestIds) : Attribute
{
    public Type Marker { get; } = marker;
    public string[] ManifestIds { get; } = manifestIds;

    /// <summary>A service whose registration means the host explicitly configured the companion.</summary>
    public Type? RegisteredService { get; set; }
}

public static class AppHostCompanionExtensions
{
    /// <summary>Keep a companion's native MVC and manifest discovery when its AppHost plugin is disabled.
    /// Call during host service registration, before adding AppHost.</summary>
    public static IServiceCollection KeepAppHostCompanion<TMarker>(this IServiceCollection services)
        => services.AddSingleton(new RetainedAppHostCompanion(typeof(TMarker).Assembly));
}

internal sealed record RetainedAppHostCompanion(Assembly Assembly);

internal static class PluginDiscovery
{
    // MVC discovers package assemblies and Umbraco reads physical App_Plugins manifests independently
    // of composer selection. Keep their native discovery and remove contributions from disabled plugins.
    internal static void ApplySelection(IUmbracoBuilder builder, IReadOnlyCollection<Assembly> foundation)
    {
        var disabled = builder.TypeLoader.GetTypes<IComposer>()
            .Where(type => typeof(IAppHostPlugin).IsAssignableFrom(type) && !foundation.Contains(type.Assembly))
            .ToArray();
        if (disabled.Length == 0) return;

        var assemblies = disabled.Select(type => type.Assembly).ToHashSet();
        var manifests = disabled.SelectMany(type => type.GetCustomAttributes<AppHostPackageManifestAttribute>())
            .Select(manifest => manifest.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retained = builder.Services.Select(d => d.ImplementationInstance).OfType<RetainedAppHostCompanion>()
            .Select(companion => companion.Assembly).ToHashSet();
        var active = builder.Services.Select(d => d.ImplementationInstance).OfType<AppHostPluginRegistration>()
            .Select(registration => registration.Plugin.GetType());
        retained.UnionWith(active.SelectMany(type => type.GetCustomAttributes<AppHostCompanionAttribute>()).Select(c => c.Marker.Assembly));
        var companions = disabled.SelectMany(type => type.GetCustomAttributes<AppHostCompanionAttribute>()).ToArray();
        retained.UnionWith(companions.Where(c => c.RegisteredService is not null &&
            builder.Services.Any(d => !d.IsKeyedService && d.ServiceType == c.RegisteredService)).Select(c => c.Marker.Assembly));
        foreach (var companion in companions.Where(c => !retained.Contains(c.Marker.Assembly) && !foundation.Contains(c.Marker.Assembly)))
        {
            assemblies.Add(companion.Marker.Assembly);
            manifests.UnionWith(companion.ManifestIds);
        }

        builder.Services.AddControllersWithViews().ConfigureApplicationPartManager(manager =>
        {
            foreach (var part in manager.ApplicationParts.OfType<AssemblyPart>()
                         .Where(part => assemblies.Contains(part.Assembly)).ToArray())
                manager.ApplicationParts.Remove(part);
        });

        if (manifests.Count == 0) return;

        var readers = builder.Services.Where(service => !service.IsKeyedService && service.ServiceType == typeof(IPackageManifestReader)).ToArray();
        foreach (var reader in readers)
            AppHostServices.Decorate<IPackageManifestReader>(builder.Services, reader, (native, _) => new SelectedManifests(native, manifests));
    }

    private sealed class SelectedManifests(IPackageManifestReader reader, HashSet<string> disabled) : IPackageManifestReader
    {
        public async Task<IEnumerable<PackageManifest>> ReadPackageManifestsAsync() =>
            (await reader.ReadPackageManifestsAsync()).Where(manifest => manifest.Id is null || !disabled.Contains(manifest.Id));
    }
}
