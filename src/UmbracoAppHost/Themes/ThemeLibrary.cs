using System.Reflection;
using UmbracoAppHost.Hosting;
using AurorisNet.AppBlocks.Setup;
using Microsoft.Extensions.FileProviders;

namespace UmbracoAppHost.Themes;

/// <summary>
/// A Razor class library that ships a theme. Register one in DI beside the library's <see cref="SiteTheme"/>, and a
/// site referencing it gets the assembly's embedded <c>Views/</c> as this library's own views are supplied: Razor finds
/// them, and the top-level ones are written to the instance template store before uSync imports. A new site's working
/// export also receives the assembly's embedded <c>uSync/</c> files at paths that neither this library nor the host's
/// export ship. The library's project sets <c>GenerateEmbeddedFilesManifest</c> and embeds both folders.
/// </summary>
public sealed record ThemeLibrary(Assembly Assembly, string? Feature)
{
    public ThemeLibrary(Assembly assembly) : this(assembly, null) { }

    internal string Name => Assembly.GetName().Name + (Feature is null ? "" : "." + Feature);
    internal IFileProvider Files => Provider();

    /// <summary>The library's embedded files, failing when the assembly has no embedded file manifest.</summary>
    internal IFileProvider RequiredFiles => Feature is null ? new ManifestEmbeddedFileProvider(Assembly)
        : new ManifestEmbeddedFileProvider(Assembly, "Features/" + Feature);

    internal IFileProvider Provider(string? directory = null)
    {
        var prefix = Feature is null ? "" : "Features/" + Feature;
        if (directory is not null) prefix = (prefix + "/" + directory).TrimStart('/');
        try
        {
            return prefix.Length == 0 ? new ManifestEmbeddedFileProvider(Assembly)
                : new ManifestEmbeddedFileProvider(Assembly, prefix);
        }
        catch (InvalidOperationException) { return new NullFileProvider(); }
    }

    internal static ThemeLibrary For(Type plugin) => new(plugin.Assembly, plugin.Assembly == typeof(IAppHostPlugin).Assembly
        ? plugin.Namespace![(typeof(IAppHostPlugin).Namespace!.Length + 1)..] : null);

    internal bool Has(string directory) => Files.GetDirectoryContents(directory).Exists;
    internal static void Register(IServiceCollection services, Assembly assembly) => Register(services, new ThemeLibrary(assembly));

    internal static void Register(IServiceCollection services, ThemeLibrary library)
    {
        if (library.Assembly == typeof(IAppHostPlugin).Assembly && library.Feature is null) return;
        if ((library.Has("Views") || library.Has("uSync") || library.Has("Relationships"))
            && !services.Any(d => d.ImplementationInstance is ThemeLibrary existing && existing == library))
            services.AddSingleton(library);
        if (library.Has("Schema")
            && !services.Any(d => d.ImplementationInstance is HostPackageDefinitions existing && existing.Library == library))
            services.AddSingleton<PackageDefinitions>(new HostPackageDefinitions(library));
    }

    internal static bool HasEmbeddedDirectory(Assembly assembly, string directory) => new ThemeLibrary(assembly).Has(directory);
    internal static bool HasEmbeddedContent(Assembly assembly) => HasEmbeddedDirectory(assembly, "Views") || HasEmbeddedDirectory(assembly, "uSync");
}

/// <summary>Registration helper for a library that ships parts of a site.</summary>
public static class AppHostLibraryExtensions
{
    /// <summary>
    /// Registers what <paramref name="assembly"/> embeds: its <c>Views/</c> and <c>uSync/</c> export (<see cref="ThemeLibrary"/>), what it adds
    /// to other packages' content types (<c>Relationships/ContentTypes/</c>), and its <c>Schema/</c> (<see cref="PackageDefinitions"/>),
    /// which is then installed at every start and before every import.
    /// </summary>
    public static IUmbracoBuilder AddAppHostLibrary(this IUmbracoBuilder builder, Assembly assembly)
    {
        ThemeLibrary.Register(builder.Services, assembly);
        return builder;
    }
}
