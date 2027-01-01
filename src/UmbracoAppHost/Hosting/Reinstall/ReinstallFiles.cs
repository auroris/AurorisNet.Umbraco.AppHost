using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using UmbracoAppHost.Themes;
using Microsoft.Extensions.FileProviders;
using uSync.BackOffice;
using uSync.BackOffice.SyncHandlers.Models;
using uSync.Core.Tracking;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallFiles
{
    internal sealed record Item(string Kind, Guid Key, string Alias, string Hash);
    internal sealed record Manifest(string Fingerprint, Item[] Items, Guid[] RegisteredKeys, string[] RegisteredLanguages);
    internal sealed record Export(string Path, XElement Xml, Item Item);
    internal sealed record Release(Manifest Manifest, Export[] Files, byte[] Marker,
        IReadOnlyDictionary<Guid, Item> Rc1Library, HashSet<string> Rc1TemplateAliases)
    {
        public string Fingerprint => Manifest.Fingerprint;
    }

    internal static ISyncTrackerBase? Tracker(IServiceProvider services, string folder)
        => services.GetRequiredService<ISyncHandlerFactory>().GetAll()
            .FirstOrDefault(handler => folder.Equals(handler.DefaultFolder, StringComparison.OrdinalIgnoreCase))?.GetBaseTracker();

    internal static Release Compose(IReadOnlyList<ThemeLibrary> foundation, string? hostExport, string workingFolder, IEnumerable<ThemeLibrary> libraries,
        Func<string, ISyncTrackerBase?>? tracker = null, Assembly? application = null, AppBlocksDefinitions? definitions = null)
    {
        var files = new Dictionary<string, Export>(StringComparer.OrdinalIgnoreCase);
        var registered = new HashSet<Guid>();
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rc1 = new Dictionary<Guid, Item>();
        var rc1Templates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var participants = new HashSet<ThemeLibrary>();
        using var markerStream = Marker().CreateReadStream();
        using var markerBytes = new MemoryStream();
        markerStream.CopyTo(markerBytes);

        void Register(string kind, Guid key, string alias)
        {
            if (kind == "Language") languages.Add(alias);
            else registered.Add(key);
        }

        var foundationOwners = new Dictionary<string, ThemeLibrary>(StringComparer.OrdinalIgnoreCase);
        var foundationPaths = new Dictionary<string, ThemeLibrary>(StringComparer.OrdinalIgnoreCase);

        void AddSource(IEnumerable<(string Path, XElement Xml)> source, bool fillMissing = false, ThemeLibrary? owner = null)
        {
            var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (path, original) in source)
            {
                var xml = original;
                var info = Describe(xml);
                if (definitions?.Owns(info.Key) == true) continue;
                if (info.Kind == "Empty") continue; // Retired keys remain in the participant's ledger.
                var id = Identity(info);
                if (!identities.Add(id)) throw new InvalidDataException($"Duplicate shipped uSync identity {id} in {path}.");
                if (owner is not null)
                {
                    if (!foundationOwners.TryAdd(id, owner)) throw new InvalidDataException($"Both {foundationOwners[id].Name} and {owner.Name} ship {id} ({path}).");
                    if (!foundationPaths.TryAdd(path, owner)) throw new InvalidDataException($"Both {foundationPaths[path].Name} and {owner.Name} ship {path}.");
                }
                if (files.TryGetValue(id, out var previous))
                {
                    if (fillMissing) continue;
                    if (previous.Item.Kind != info.Kind)
                        throw new InvalidDataException($"The uSync key {info.Key} is shared by {previous.Item.Kind} and {info.Kind}.");
                    if (previous.Item.Hash == info.Hash) continue;
                    var folder = path.Split('/')[0];
                    var native = tracker?.Invoke(folder)
                        ?? throw new InvalidDataException($"No uSync merge tracker is available for {folder} ({info.Alias}).");
                    xml = native.MergeFiles(new XElement(previous.Xml), new XElement(xml))
                        ?? throw new InvalidDataException($"uSync could not merge {info.Kind} {info.Alias} ({info.Key}).");
                    info = Describe(xml);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(id, Identity(info)))
                        throw new InvalidDataException($"uSync changed the identity of {path} during merge.");
                }
                files[id] = new Export(path, xml, info);
                Register(info.Kind, info.Key, info.Alias);
            }
        }

        void ReadParticipant(ThemeLibrary assembly)
        {
            if (!participants.Add(assembly)) return;
            foreach (var entry in USyncExportLedger.Read(assembly))
            {
                Register(entry.Kind, entry.Key, entry.Alias);
                if (entry.Rc1TemplateAlias) rc1Templates.Add(entry.Alias);
            }
            if (!HasEmbeddedDirectory(assembly, "uSyncBaselines")) return;
            foreach (var (_, xml) in Embedded(assembly.Files, "uSyncBaselines/rc1"))
            {
                var item = Describe(xml);
                if (item.Kind != "Element") continue;
                rc1.Add(item.Key, item);
                registered.Add(item.Key);
            }
        }

        var appLibrary = application is null ? null : new ThemeLibrary(application);
        var themes = libraries.Distinct().ToArray();
        var relationships = ContentTypeRelationships.Read(foundation.Concat(themes));
        foreach (var assembly in foundation.Distinct().Where(assembly => HasEmbeddedDirectory(assembly, "uSync")))
            AddSource(Embedded(assembly.Files, "uSync")
                .Select(file => (file.Path, relationships.Apply(file.Xml))), owner: assembly);
        if (application is not null && HasEmbeddedDirectory(application, "uSync"))
            AddSource(Embedded(new ManifestEmbeddedFileProvider(application), "uSync"));
        if (hostExport is not null)
            AddSource(PhysicalExport(hostExport, workingFolder));
        foreach (var theme in themes.Where(t => t != appLibrary && !foundation.Contains(t))) AddSource(Embedded(theme.Files, "uSync").Select(file => (file.Path, relationships.Apply(file.Xml))), fillMissing: true);
        foreach (var assembly in themes.Concat(foundation).Append(new ThemeLibrary(typeof(ReinstallFiles).Assembly)).Concat(appLibrary is null ? [] : [appLibrary]).Distinct())
            ReadParticipant(assembly);

        var schemaItems = new List<Item>();
        foreach (var source in (definitions?.Packages ?? [])
                     .Select(package => package as HostPackageDefinitions ?? new HostPackageDefinitions(package.Assembly))
                     .Where(package => participants.Contains(package.Library)))
        {
            foreach (var xml in source.Exports("ContentTypes").Concat(source.Exports("DataTypes")))
            {
                var item = Describe(xml);
                Register(item.Kind, item.Key, item.Alias);
                schemaItems.Add(item);
            }
        }
        var effective = files.Values.OrderBy(f => Identity(f.Item), StringComparer.OrdinalIgnoreCase).ToArray();
        var items = effective.Select(f => f.Item).Concat(schemaItems.OrderBy(i => i.Key)).ToArray();
        var keys = registered.Order().ToArray();
        var isos = languages.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var fingerprint = Hash(JsonSerializer.Serialize(new { items, keys, isos }));
        return new Release(new Manifest(fingerprint, items, keys, isos), effective, markerBytes.ToArray(), rc1, rc1Templates);
    }

    private static IFileInfo Marker() => new ManifestEmbeddedFileProvider(typeof(ReinstallFiles).Assembly, "uSync").GetFileInfo("usync.config");

    private static IEnumerable<(string Path, XElement Xml)> Embedded(IFileProvider provider, string root, string relative = "")
    {
        foreach (var entry in provider.GetDirectoryContents(root))
        {
            var path = string.IsNullOrEmpty(relative) ? entry.Name : relative + "/" + entry.Name;
            if (entry.IsDirectory)
            {
                foreach (var child in Embedded(provider, (root + "/" + entry.Name).TrimStart('/'), path)) yield return child;
            }
            else if (!path.Equals("usync.config", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".config", StringComparison.OrdinalIgnoreCase))
            {
                using var stream = entry.CreateReadStream();
                yield return (path, XElement.Load(stream));
            }
        }
    }

    private static IEnumerable<(string Path, XElement Xml)> PhysicalExport(string root, string working)
    {
        var workingRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(working));
        var generated = GeneratedExport.Read(root);
        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            foreach (var file in SafeFiles(folder, workingRoot))
                if (file.EndsWith(".config", StringComparison.OrdinalIgnoreCase) && !generated.IsUnchanged(file))
                    yield return (Path.GetRelativePath(root, file).Replace('\\', '/'), XElement.Load(file));
        }
    }

    private static IEnumerable<string> SafeFiles(string folder, string? exclude = null)
    {
        if (Path.GetFullPath(folder).Equals(exclude, StringComparison.OrdinalIgnoreCase)) yield break;
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"The uSync folder contains a link: {folder}");
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"The uSync folder contains a link: {file}");
            yield return file;
        }
        foreach (var directory in Directory.EnumerateDirectories(folder))
            foreach (var file in SafeFiles(directory, exclude)) yield return file;
    }

    private static Item Describe(XElement xml)
    {
        var kind = xml.Name.LocalName;
        if (kind == "DocumentType" || kind == "DataType" && xml.Attribute("Definition") is not null)
            return new Item(kind == "DocumentType" ? "ContentType" : kind, AurorisNet.AppBlocks.Setup.PackageDefinitions.Key(xml),
                AurorisNet.AppBlocks.Setup.PackageDefinitions.Alias(xml), Hash(xml.ToString(SaveOptions.DisableFormatting)));
        var key = Guid.Parse((string?)xml.Attribute("Key") ?? throw new InvalidDataException($"Missing uSync key on {kind}."));
        var alias = (kind == "Language" ? (string?)xml.Element("IsoCode") : null) ?? (string?)xml.Attribute("Alias") ?? "";
        var normalized = new XElement(xml);
        if (kind == "Element")
        {
            // uSync exports the times of an installer's save on each fresh capture.
            normalized.Element("Info")?.Elements().Where(e => e.Name.LocalName is "CreateDate" or "UpdateDate").Remove();
        }
        return new Item(kind, key, alias, Hash(normalized.ToString(SaveOptions.DisableFormatting)));
    }

    // XElement writes the line ends of the system it runs on. One release has one fingerprint everywhere, the one Windows gives.
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\r\n"))));
    private static string Identity(Item item) => item.Kind == "Language" ? "Language/" + item.Alias : item.Key.ToString("D");

    internal static void SeedWorkingCopy(Release release, string workingFolder)
    {
        var marker = Path.Combine(workingFolder, "usync.config");
        Directory.CreateDirectory(workingFolder);
        var staged = new HashSet<string>(SafeFiles(workingFolder).Select(f => Path.GetRelativePath(workingFolder, f).Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);
        var keys = release.Files.Select(f => f.Item.Key).ToHashSet();
        var languages = release.Manifest.RegisteredLanguages.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in staged.Where(p => p.Contains('/') && p.EndsWith(".config", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            var xml = XElement.Load(Path.Combine(workingFolder, path));
            var shipped = path.StartsWith("Languages/", StringComparison.OrdinalIgnoreCase)
                ? languages.Contains((string?)xml.Element("IsoCode") ?? (string?)xml.Attribute("Alias") ?? "")
                : Guid.TryParse((string?)xml.Attribute("Key"), out var key) && keys.Contains(key);
            if (!shipped) continue;
            File.Delete(Path.Combine(workingFolder, path));
            staged.Remove(path);
        }
        foreach (var file in release.Files)
        {
            var path = Available(file.Path, file.Item.Key, staged);
            WriteXml(workingFolder, path, file.Xml);
            staged.Add(path);
        }
        if (!File.Exists(marker)) CopyMissing(marker, () => new MemoryStream(release.Marker, writable: false));
    }

    private static string Available(string path, Guid key, HashSet<string> used)
    {
        if (!used.Contains(path)) return path;
        var extension = Path.GetExtension(path);
        var stem = path[..^extension.Length] + "_" + uSync.Core.StringExtensions.ToShortKeyString(key, 8);
        var candidate = stem + extension;
        for (var n = 2; used.Contains(candidate); n++) candidate = stem + "_" + n + extension;
        return candidate;
    }

    internal static bool HasEmbeddedDirectory(ThemeLibrary library, string directory) => library.Has(directory);
    internal static bool HasEmbeddedDirectory(Assembly assembly, string directory) => ThemeLibrary.HasEmbeddedDirectory(assembly, directory);

    // Startup can resolve uSync settings concurrently. Publish complete files and keep the first writer's copy.
    private static bool CopyMissing(string target, Func<Stream> openSource)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        using var source = openSource();
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (output) source.CopyTo(output);
            try { File.Move(temporary, target); }
            catch (IOException) when (File.Exists(target)) { return false; }
            return true;
        }
        finally { File.Delete(temporary); }
    }

    private static void WriteXml(string root, string relative, XElement xml)
    {
        var target = Path.Combine(root, relative);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        // Inspection must still be able to read the old export if staging is interrupted.
        var temporary = Path.Combine(directory, Path.GetRandomFileName());
        var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) xml.Save(output);
            File.Move(temporary, target, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
