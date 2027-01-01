using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Razor.RuntimeCompilation;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Infrastructure.Migrations.Notifications;
using UmbracoAppHost.Website;
using AurorisNet.AppBlocks.Publishing;
using UmbracoAppHost.Themes;
using uSync.BackOffice;
using uSync.BackOffice.Configuration;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// Supplies Umbraco’s instance-owned template store and the Razor providers for participating libraries.
/// </summary>
internal static class SharedViews
{
    private const string Imports = "_ViewImports.cshtml";

    private static readonly IFileProvider CoreResources = new ManifestEmbeddedFileProvider(typeof(SharedViews).Assembly);

    public static void Configure(IServiceCollection services)
    {
        services.AddSingleton<InstanceViews>();
        AppHostServices.Decorate<Umbraco.Cms.Core.Hosting.IHostingEnvironment>(services, (native, provider) =>
            new TemplateHostingEnvironment(native, provider.GetRequiredService<InstanceViews>()));
        services.TryAddScoped<IPageVisitor, UmbracoPageVisitor>();
        services.TryAddScoped<ISiteNavigation, EmptySiteNavigation>();
        services.TryAddScoped<SiteLanguages>();
        services.Configure<MvcOptions>(options => options.Filters.Add(new PageCacheResponseFilter()));

        // Umbraco 18 uses runtime compilation for templates edited in the backoffice.
#pragma warning disable ASPDEPR003
        services.AddOptions<MvcRazorRuntimeCompilationOptions>().Configure<IEnumerable<ThemeLibrary>, IEnumerable<AppHostPluginRegistration>, InstanceViews>((options, libraries, registrations, views) =>
        {
            options.FileProviders.Insert(0, views.Files);
            foreach (var library in Ordered(libraries, registrations).Reverse()) options.FileProviders.Add(library.Files);
        });
#pragma warning restore ASPDEPR003
    }

    // Packaged features supply the defaults. A site library may register before Umbraco discovers the plugin composers.
    internal static IReadOnlyList<ThemeLibrary> Ordered(IEnumerable<ThemeLibrary> libraries, IEnumerable<AppHostPluginRegistration> registrations)
    {
        var foundation = registrations.Select(registration => ThemeLibrary.For(registration.Plugin.GetType())).ToHashSet();
        return libraries.OrderBy(library => foundation.Contains(library) ? 0 : 1).ToArray();
    }

    internal static void EnsureImports(string root)
    {
        // Umbraco writes registered templates to the host. Keep their imports available to
        // both runtime compilation and the host's next normal Visual Studio build.
        var imports = Path.Combine(root, "Views", Imports);
        var exists = File.Exists(imports);
        if (exists)
        {
            // Replace only the exact generated imports from the pre-plugin release.
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text(File.ReadAllText(imports)))));
            if (hash != "296d4fa636267ed1a13cc2b51cdb947d851a9a02c903dc3e7c1f0c25ce193e0b") return;
        }
        WriteAtomic(imports, CoreResources.GetFileInfo("Hosting/" + Imports).CreateReadStream, overwrite: exists);
    }

    /// <summary>
    /// Writes each view name's winning version: this library's first, then each theme library's in order, so the last that ships
    /// a name wins, and then the site's own. An edit made in the backoffice stays until the winning version itself changes.
    /// </summary>
    internal static void EnsureTemplates(string root, ILogger logger, IEnumerable<IFileProvider> sources, IFileProvider? site = null)
    {
        // uSync exports template registrations, not their Razor bodies. Supply the views
        // before importing those registrations so Umbraco never writes empty template stubs.
        var winners = new Dictionary<string, IFileInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in sources.SelectMany(files => files.GetDirectoryContents("Views"))
            .Where(file => !file.IsDirectory && file.Name.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)))
            winners["Views/" + file.Name] = file;
        // A host may add its own usings to the imports.
        if (File.Exists(Path.Combine(root, "Views", Imports))) winners.Remove("Views/" + Imports);
        if (site is not null) AddSiteViews(site, "Views", winners);
        var edited = winners.Where(view => Supply(view.Value, root, view.Key)).Select(view => view.Key).ToList();
        if (edited.Count > 0)
            logger.LogWarning("An update replaced these views in {Root}, which had been edited there: {Names}. Put the changes back if they are still needed.",
                root, string.Join(", ", edited));
    }

    private static void AddSiteViews(IFileProvider site, string directory, Dictionary<string, IFileInfo> winners)
    {
        foreach (var file in site.GetDirectoryContents(directory))
        {
            var relative = directory + "/" + file.Name;
            if (file.IsDirectory) AddSiteViews(site, relative, winners);
            else if (relative.EndsWith(".cshtml", StringComparison.OrdinalIgnoreCase)) winners[relative] = file;
        }
    }

    /// <summary>Writes a view when it is new or its source changed since it was last written here. True when that replaced an edit.</summary>
    private static bool Supply(IFileInfo source, string root, string relative)
    {
        static string Digest(string view) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text(view))));
        var target = Path.Combine(root, relative);
        var stamp = Path.Combine(root, ".source", relative + ".sha256");
        var shipped = Digest(Read(source));
        var supplied = File.Exists(stamp) ? File.ReadAllText(stamp) : null;
        var exists = File.Exists(target);
        if (exists && supplied == shipped) return false;
        var current = exists ? Digest(File.ReadAllText(target)) : null;
        if (current != shipped) WriteAtomic(target, source.CreateReadStream, overwrite: exists);
        WriteAtomic(stamp, () => new MemoryStream(Encoding.ASCII.GetBytes(shipped)), overwrite: true);
        return current is not null && current != shipped && supplied is not null && current != supplied;
    }

    private static void WriteAtomic(string target, Func<Stream> openSource, bool overwrite)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        using var source = openSource();
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (output) source.CopyTo(output);
            try { File.Move(temporary, target, overwrite); }
            catch (IOException) when (!overwrite && File.Exists(target)) { }
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>
    /// A view's text as Umbraco keeps it: registering a template rewrites the byte-order mark and the line endings and
    /// drops the final line break, none of which makes the host's copy differ.
    /// </summary>
    private static string Text(string view) => view.TrimStart('﻿').Replace("\r\n", "\n").TrimEnd('\n');

    private static string Read(IFileInfo file)
    {
        using var reader = new StreamReader(file.CreateReadStream());
        return reader.ReadToEnd();
    }
}

/// <summary>
/// Materializes packaged views (<see cref="SharedViews"/>) and unmanaged working uSync exports (<see cref="USyncFiles"/>)
/// at most once per host startup, outside options configuration callbacks so <c>appsettings.json</c> reloads never trigger
/// repeated synchronous disk scans or writes.
/// </summary>
internal sealed class StartupMaterializer(
    IWebHostEnvironment environment,
    InstanceViews views,
    IConfiguration configuration,
    IOptions<uSyncSettings> uSync,
    ILoggerFactory loggers,
    IEnumerable<ThemeLibrary> libraries,
    AppHostPluginRegistration[] registrations,
    bool managed,
    ThemeLibrary[] foundation)
    : INotificationHandler<UnattendedInstallNotification>,
      INotificationHandler<UmbracoApplicationStartingNotification>,
      INotificationHandler<uSyncImportStartingNotification>
{
    private readonly Lock sync = new();
    private bool initialized;

    public void EnsureInitialized()
    {
        if (initialized) return;
        lock (sync)
        {
            if (initialized) return;
            // A site's physical templates override package defaults. Umbraco edits its own instance copy.
            var sources = SharedViews.Ordered(libraries, registrations).Select(library => library.Files);
            SharedViews.EnsureTemplates(views.Root, loggers.CreateLogger(typeof(SharedViews)), sources, environment.ContentRootFileProvider);
            SharedViews.EnsureImports(views.Root);
            if (!managed)
            {
                var working = Path.GetFullPath(uSync.Value.RootFolder, environment.ContentRootPath);
                USyncFiles.EnsureWorkingCopy(foundation, working,
                    USyncFiles.HostExport(configuration, environment.ContentRootPath, working),
                    loggers.CreateLogger(typeof(USyncFiles)), libraries);
            }
            initialized = true;
        }
    }

    public void Handle(UnattendedInstallNotification notification) => EnsureInitialized();
    public void Handle(UmbracoApplicationStartingNotification notification) => EnsureInitialized();
    public void Handle(uSyncImportStartingNotification notification) => EnsureInitialized();
}
