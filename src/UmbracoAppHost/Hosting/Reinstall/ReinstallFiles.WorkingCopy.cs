using UmbracoAppHost.Themes;
using Microsoft.Extensions.FileProviders;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallFiles
{
    /// <summary>
    /// Supplies a working folder that has no <c>usync.config</c>: the library's export, then every file of
    /// <paramref name="hostExport"/> at a path the library does not ship, then the same of each theme library's export.
    /// Existing files are never overwritten.
    /// </summary>
    internal static void EnsureWorkingCopy(IReadOnlyList<ThemeLibrary> foundation, string destination, string? hostExport, ILogger logger, IEnumerable<ThemeLibrary> libraries)
    {
        const string marker = "usync.config";
        var markerPath = Path.Combine(destination, marker);
        if (File.Exists(markerPath)) return;
        var shipped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relationships = ContentTypeRelationships.Read(foundation.Concat(libraries));
        foreach (var assembly in foundation.Distinct().Where(assembly => HasEmbeddedDirectory(assembly, "uSync")))
            CopyDirectory(assembly.Provider("uSync"), "/", destination);
        if (hostExport is not null)
        {
            var working = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)) + Path.DirectorySeparatorChar;
            var generated = GeneratedExport.Read(hostExport);
            var copied = 0;
            foreach (var file in Directory.EnumerateFiles(hostExport, "*.config", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(hostExport, file);
                var target = Path.Combine(destination, relative);
                // uSync's default working folder, uSync/v18, sits inside a host's uSync folder.
                if (shipped.Contains(relative) || file.StartsWith(working, StringComparison.OrdinalIgnoreCase) || File.Exists(target) || generated.IsUnchanged(file)) continue;
                if (CopyMissing(target, () => File.OpenRead(file))) copied++;
            }
            logger.LogInformation("Copied {Count} files of the host's export {HostExport} to the working uSync folder {Destination}.", copied, hostExport, destination);
        }
        foreach (var library in libraries) CopyLibraryExport(library.Files, "uSync", destination);
        // A failed first boot must leave the folder eligible for another attempt.
        CopyMissing(markerPath, Marker().CreateReadStream);

        void CopyLibraryExport(IFileProvider files, string sourceDirectory, string targetDirectory)
        {
            foreach (var file in files.GetDirectoryContents(sourceDirectory))
            {
                var target = Path.Combine(targetDirectory, file.Name);
                if (file.IsDirectory) { CopyLibraryExport(files, sourceDirectory + "/" + file.Name, target); continue; }
                if (!file.Name.EndsWith(".config", StringComparison.OrdinalIgnoreCase) || shipped.Contains(Path.GetRelativePath(destination, target)) || File.Exists(target)) continue;
                CopyMissing(target, () => relationships.Open(file, sourceDirectory["uSync".Length..]));
            }
        }

        void CopyDirectory(IFileProvider baseline, string sourceDirectory, string targetDirectory)
        {
            foreach (var file in baseline.GetDirectoryContents(sourceDirectory))
            {
                var target = Path.Combine(targetDirectory, file.Name);
                if (file.IsDirectory) { CopyDirectory(baseline, sourceDirectory.TrimEnd('/') + "/" + file.Name, target); continue; }
                if (!file.Name.EndsWith(".config", StringComparison.OrdinalIgnoreCase)) continue;
                if (!shipped.Add(Path.GetRelativePath(destination, target))) throw new InvalidDataException($"Multiple foundation exports ship {target}.");
                if (target == markerPath || File.Exists(target)) continue;
                CopyMissing(target, () => relationships.Open(file, sourceDirectory));
            }
        }
    }
}
