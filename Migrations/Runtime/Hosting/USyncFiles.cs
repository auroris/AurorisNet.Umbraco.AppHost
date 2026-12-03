using Microsoft.Extensions.FileProviders;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Hosting;

/// <summary>The packaged source baseline; working exports always go to the instance.</summary>
internal static class USyncFiles
{
    /// <summary>The host's own saved export, relative to its <see cref="AppHostProject"/> root; empty disables it.</summary>
    public const string HostExportSetting = "UmbracoAppHost:HostExport";

    private static readonly IFileProvider Files = new ManifestEmbeddedFileProvider(typeof(USyncFiles).Assembly, "uSync");

    /// <summary>
    /// The folder <see cref="HostExportSetting"/> names (default <c>uSync</c>) as an absolute path, or null when the
    /// setting is empty, the folder does not exist, or it is the working folder itself.
    /// </summary>
    public static string? HostExport(IConfiguration configuration, string contentRoot, string workingFolder)
    {
        if ((configuration[HostExportSetting] ?? "uSync") is not { Length: > 0 } setting) return null;
        var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(setting, AppHostProject.Root(configuration, contentRoot)));
        return Directory.Exists(folder) && !folder.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingFolder)), StringComparison.OrdinalIgnoreCase)
            ? folder : null;
    }

    public static void EnsureWorkingCopy(string destination, string? hostExport, ILogger logger, IEnumerable<ThemeLibrary>? libraries = null)
        => ReinstallFiles.EnsureWorkingCopy(Files, destination, hostExport, logger, (libraries ?? []).Select(library => library.Files));
}
