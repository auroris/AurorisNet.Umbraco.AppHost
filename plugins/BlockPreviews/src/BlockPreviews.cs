using System.Text.Json;
using AurorisNet.AppBlocks.Blocks;
using AurorisNet.AppBlocks.Setup;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Manifest;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Infrastructure.Manifest;
using Umbraco.Community.BlockPreview;
using Umbraco.Community.BlockPreview.Controllers;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.BlockPreviews;

/// <summary>Razor previews for conventional blocks, alongside AppBlocks' own authoring views.</summary>
internal static class BlockPreviews
{
    /// <summary>Sets the block grid custom properties from the data attributes of the <c>blockgrid/</c> partials.</summary>
    internal const string GridStylesheet = "/App_Plugins/BlockPreviews.Host/block-grid.css";

    public static void Configure(IServiceCollection services)
    {
        services.AddOptions<BlockPreviewOptions>()
            .Configure<IEnumerable<PackageDefinitions>, SiteThemeCatalog, IOptions<HostingSettings>>((options, schemas, themes, hosting) =>
            {
                // AppBlocks owns its core elements and their authoring views. Other libraries can ship
                // ordinary elements with Razor previews; only their registered AppBlocks take this path.
                // DI-created plugins are merged after boot (and on settings requests) to avoid cycles
                // while Umbraco constructs PropertyValueConverterCollection during unattended install.
                // The core's elements are those of its own assembly and of the default packs it references.
                var core = typeof(AurorisNet.AppBlocks.AppBlocksExtensions).Assembly;
                var owners = core.GetReferencedAssemblies().Select(name => name.Name).Append(core.GetName().Name).ToHashSet(StringComparer.Ordinal);
                var aliases = schemas.Where(schema => owners.Contains(schema.Assembly.GetName().Name))
                    .DistinctBy(schema => schema.Assembly)
                    .SelectMany(schema => schema.Definitions("ContentTypes"))
                    .Where(definition => (bool?)definition.Element("Info")?.Element("IsElement") == true)
                    .Select(PackageDefinitions.Alias)
                    .Concat(services.Where(d => d.ServiceType == typeof(IAppBlockPlugin) && !d.IsKeyedService)
                        .Select(d => d.ImplementationInstance).OfType<IAppBlockPlugin>()
                        .Select(plugin => plugin.Alias).Where(alias => !string.IsNullOrWhiteSpace(alias)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var themeStylesheets = ThemeStylesheets(themes).ToArray();
                var prefix = hosting.Value.ApplicationVirtualPath?.TrimEnd('/') ?? "";
                foreach (var settings in SettingsOf(options))
                {
                    settings.IgnoredContentTypes = [.. settings.IgnoredContentTypes.Concat(aliases).Distinct(StringComparer.OrdinalIgnoreCase)];
#pragma warning disable CS0618 // BlockPreview still places the singular Stylesheet before Stylesheets.
                    if (settings.Stylesheet is { Length: > 0 } stylesheet)
                        settings.Stylesheet = PrefixPath(prefix, stylesheet);
#pragma warning restore CS0618
                    // The shared grid partials carry their geometry in data attributes; GridStylesheet turns them into
                    // Umbraco's custom properties in a preview whichever theme, or none, the site registers.
                    var combined = (settings.Stylesheets ?? []).Append(GridStylesheet).Concat(themeStylesheets).Distinct(StringComparer.OrdinalIgnoreCase);
                    settings.Stylesheets = combined.Select(path => PrefixPath(prefix, path)).ToList();
                }
            });
        services.AddSingleton<IPackageManifestReader, ThemePreviewStylesManifest>();
        services.Configure<MvcOptions>(options => options.Filters.Add(new BlockPreviewSelection()));
    }

    internal static void AddPluginAliases(BlockPreviewOptions options, IEnumerable<IAppBlockPlugin> plugins)
    {
        var aliases = plugins.Select(plugin => plugin.Alias).Where(alias => !string.IsNullOrWhiteSpace(alias)).ToArray();
        if (aliases.Length == 0) return;
        foreach (var settings in SettingsOf(options))
        {
            var merged = settings.IgnoredContentTypes.Concat(aliases).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (merged.Count != settings.IgnoredContentTypes.Count)
                settings.IgnoredContentTypes = merged;
        }
    }

    private static IEnumerable<string> ThemeStylesheets(SiteThemeCatalog catalog)
        => catalog.Themes.Select(theme => theme.Stylesheet)
            .Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => path!.Trim());

    private static BlockTypeSettings[] SettingsOf(BlockPreviewOptions options)
        => [options.BlockGrid, options.BlockList, options.RichText, options.SingleBlock];

    internal sealed class BlockPreviewPluginAliases(IRuntimeState runtime, IOptions<BlockPreviewOptions> options, IServiceScopeFactory scopes)
        : INotificationHandler<UmbracoApplicationStartedNotification>
    {
        public void Handle(UmbracoApplicationStartedNotification notification)
        {
            if (runtime.Level != RuntimeLevel.Run) return;
            using var scope = scopes.CreateScope();
            AddPluginAliases(options.Value, scope.ServiceProvider.GetServices<IAppBlockPlugin>());
        }
    }

    internal static string PrefixPath(string prefix, string path)
        => prefix.Length > 0 && path.StartsWith('/') && !path.StartsWith("//")
            && path != prefix && !path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)
            ? prefix + path : path;

    /// <summary>Exposes registered <see cref="SiteTheme.Stylesheet"/> paths to AppBlocks' custom backoffice previews.</summary>
    private sealed class ThemePreviewStylesManifest(SiteThemeCatalog themes, IOptions<HostingSettings> hosting) : IPackageManifestReader
    {
        public Task<IEnumerable<PackageManifest>> ReadPackageManifestsAsync()
        {
            var prefix = hosting.Value.ApplicationVirtualPath?.TrimEnd('/') ?? "";
            var stylesheets = ThemeStylesheets(themes)
                .Select(path => PrefixPath(prefix, path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (stylesheets.Length == 0) return Task.FromResult<IEnumerable<PackageManifest>>([]);

            return Task.FromResult<IEnumerable<PackageManifest>>([new PackageManifest
            {
                Id = "UmbracoAppHost.PreviewThemeStyles",
                Name = "UmbracoAppHost theme preview styles",
                Version = "1.0.0",
                Extensions = [
                    JsonSerializer.SerializeToElement(new
                    {
                        type = "appEntryPoint",
                        alias = "UmbracoAppHost.PreviewThemeStyles",
                        name = "Theme preview stylesheets",
                        js = "/App_Plugins/BlockPreviews.Host/entrypoint.js",
                        meta = new { stylesheets },
                    }),
                ],
            }]);
        }
    }

    // BlockPreview 6.3 returns an empty ContentTypes array when every element is excluded,
    // but its client interprets that array as a wildcard. Disable only that empty selection.
    private sealed class BlockPreviewSelection : ActionFilterAttribute
    {
        public override void OnActionExecuting(ActionExecutingContext context)
        {
            if (context.Controller is not BlockPreviewApiController ||
                context.ActionDescriptor is not ControllerActionDescriptor { MethodInfo.Name: nameof(BlockPreviewApiController.GetSettings) }) return;

            // The native action subtracts these aliases when it builds the list of eligible elements.
            var services = context.HttpContext.RequestServices;
            AddPluginAliases(services.GetRequiredService<IOptions<BlockPreviewOptions>>().Value, services.GetServices<IAppBlockPlugin>());
        }

        public override void OnResultExecuting(ResultExecutingContext context)
        {
            if (context.Controller is not BlockPreviewApiController
                || context.Result is not ObjectResult { Value: BlockPreviewOptions options }) return;

            foreach (var settings in SettingsOf(options))
                if (settings.IgnoredContentTypes.Count > 0 && settings.ContentTypes?.Count == 0)
                    settings.Enabled = false;
        }
    }
}
