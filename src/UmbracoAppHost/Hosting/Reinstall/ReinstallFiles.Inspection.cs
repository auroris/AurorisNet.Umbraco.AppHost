using System.Data;
using System.Data.Common;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using AurorisNet.AppBlocks.Setup;
using Umbraco.Cms.Core.Models;
using uSync.BackOffice.Legacy.Migrators;
using File = System.IO.File;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallFiles
{
    [JsonConverter(typeof(JsonStringEnumConverter<LibraryChange>))]
    internal enum LibraryChange { Added, Changed, Retired, Unchanged }
    internal sealed record LibraryItem(Guid Key, string Alias, LibraryChange Change, bool ExistsOnSite);
    internal sealed record Plan(string[] Problems, string[] Remove, string[] Keep, Dictionary<string, string> Install)
    {
        public LibraryItem[] Library { get; init; } = [];
        /// <summary>The items the import takes from the site's own exports.</summary>
        [JsonIgnore] public Guid[] Preserved { get; init; } = [];
    }

    private sealed record Node(Guid Key, string Name, string Kind);
    private sealed record Working(string Path, string Kind, string Alias, Guid Key, string? Marker);

    internal static async Task<Plan> InspectAsync(DbConnection db, string workingFolder, Release release,
        Manifest? previous, CancellationToken ct)
    {
        var open = db.State == ConnectionState.Closed;
        if (open) await db.OpenAsync(ct);
        try
        {
            var owned = await InstallerKeysAsync(db, ct);
            var nodes = new List<Node>();
            await using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT n.uniqueId, n.text, n.nodeObjectType
                    FROM umbracoNode n
                    JOIN umbracoContent c ON c.nodeId=n.id
                    WHERE n.trashed=0 AND n.id>0
                    """;
                var kinds = new Dictionary<Guid, string> {
                    [UmbracoObjectTypes.Document.GetGuid()] = "Content", [UmbracoObjectTypes.Media.GetGuid()] = "Media",
                    [UmbracoObjectTypes.Element.GetGuid()] = "Element", [UmbracoObjectTypes.DocumentBlueprint.GetGuid()] = "Content" };
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    if (kinds.TryGetValue(rows.GetGuid(2), out var kind))
                        nodes.Add(new Node(rows.GetGuid(0), rows.GetString(1), kind));
            }
            return Inspect(workingFolder, release, previous, nodes, owned);
        }
        finally { if (open) await db.CloseAsync(); }
    }

    internal static async Task<HashSet<Guid>> InstallerKeysAsync(DbConnection db, CancellationToken ct)
    {
        var owned = new HashSet<Guid>();
        await using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT [key] FROM umbracoKeyValue WHERE [key] LIKE @ownedNode OR [key] LIKE @definition";
            // Neither prefix contains a LIKE wildcard, so the patterns match exactly the keys AppBlocks writes.
            AddPrefix(cmd, "@ownedNode", OwnedNodeInstaller.KeyPrefix);
            AddPrefix(cmd, "@definition", SchemaInstaller.RecordPrefix);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            while (await rows.ReadAsync(ct))
            {
                var key = rows.GetString(0);
                if (Guid.TryParse(key.AsSpan(key.LastIndexOf(':') + 1), out var id)) owned.Add(id);
            }
        }
        return owned;
    }

    private static void AddPrefix(DbCommand cmd, string name, string prefix)
    {
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.String;
        parameter.Value = prefix + "%";
        cmd.Parameters.Add(parameter);
    }

    internal static Plan InspectFolder(string workingFolder, Release release, Manifest? previous) => Inspect(workingFolder, release, previous, null, []);

    private static Plan Inspect(string workingFolder, Release release, Manifest? previous, List<Node>? nodes, HashSet<Guid> owned)
    {
        var problems = new List<string>();
        var managed = release.Manifest.RegisteredKeys.Concat(previous?.RegisteredKeys ?? []).Concat(owned).ToHashSet();
        var languages = release.Manifest.RegisteredLanguages.Concat(previous?.RegisteredLanguages ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = Directory.Exists(workingFolder) ? SafeFiles(workingFolder).Select(f => Path.GetRelativePath(workingFolder, f).Replace('\\', '/')).ToArray() : [];
        var working = new List<Working>();
        foreach (var path in all.Where(p => p.Contains('/') && p.EndsWith(".config", StringComparison.OrdinalIgnoreCase)))
        {
            var x = XElement.Load(Path.Combine(workingFolder, path));
            if (!Guid.TryParse((string?)x.Attribute("Key"), out var key))
                throw new InvalidDataException($"The working export {path} has no uSync key.");
            var alias = (string?)x.Element("IsoCode") ?? (string?)x.Attribute("Alias") ?? "";
            var file = new Working(path, x.Name.LocalName, alias, key, x.Name == "Empty" ? (string?)x.Attribute("Change") ?? "" : null);
            working.Add(file);
            if (previous is null && path.StartsWith("Templates/", StringComparison.OrdinalIgnoreCase) && release.Rc1TemplateAliases.Contains(alias))
                managed.Add(key);
        }
        var existing = nodes?.Select(n => n.Key).ToHashSet() ?? working.Where(f => f.Marker is null).Select(f => f.Key).ToHashSet();
        var priorElements = previous is null ? release.Rc1Library : previous.Items.Where(i => i.Kind == "Element").ToDictionary(i => i.Key);
        var nextElements = release.Manifest.Items.Where(i => i.Kind == "Element").ToDictionary(i => i.Key);
        var library = new List<LibraryItem>();
        foreach (var key in priorElements.Keys.Union(nextElements.Keys).Order())
        {
            priorElements.TryGetValue(key, out var prior);
            nextElements.TryGetValue(key, out var next);
            var change = (prior, next) switch {
                (null, _) => LibraryChange.Added,
                (_, null) => LibraryChange.Retired,
                _ when prior.Hash == next.Hash => LibraryChange.Unchanged,
                _ => LibraryChange.Changed,
            };
            library.Add(new(key, (next ?? prior)!.Alias, change, existing.Contains(key)));
        }
        var sameLibrary = library.Where(i => i.Change == LibraryChange.Unchanged).Select(i => i.Key).ToHashSet();
        var real = working.Where(f => f.Marker is null).ToLookup(f => f.Key);
        // On Linux a full export adds accessPage.config beside the release's accesspage.config. Both belong to one item, and both go.
        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in working)
        {
            var shipped = file.Path.StartsWith("Languages/", StringComparison.OrdinalIgnoreCase) ? languages.Contains(file.Alias) : managed.Contains(file.Key);
            var preserve = !shipped || sameLibrary.Contains(file.Key) && existing.Contains(file.Key);
            if (!preserve) removed.Add(file.Path);
            else if (file.Marker is "Delete" && existing.Contains(file.Key))
                problems.Add($"The uSync delete marker {file.Path} refers to a live item that the upgrade must preserve ({file.Key}).");
        }
        var retainedItems = working.Where(f => f.Marker is null && !removed.Contains(f.Path)).ToArray();
        foreach (var duplicate in retainedItems.GroupBy(f => (Folder: f.Path.Split('/')[0].ToUpperInvariant(), f.Key)).Where(g => g.Count() > 1))
            problems.Add($"Multiple uSync files for {duplicate.Key.Key}: {string.Join(", ", duplicate.Select(f => f.Path))}.");
        foreach (var duplicate in retainedItems.Where(f => f.Kind == "Language").GroupBy(f => f.Alias, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"Multiple uSync files for language {duplicate.Key}: {string.Join(", ", duplicate.Select(f => f.Path))}.");
        var keep = all.Where(p => !removed.Contains(p)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var used = keep.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var install = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in release.Files.Where(f => !sameLibrary.Contains(f.Item.Key)))
        {
            var path = Available(file.Path, file.Item.Key, used);
            used.Add(path);
            install[Identity(file.Item)] = path;
        }

        foreach (var node in nodes ?? [])
            if ((!managed.Contains(node.Key) || sameLibrary.Contains(node.Key)) && !real[node.Key].Any(f => f.Kind == node.Kind))
                problems.Add($"Missing {node.Kind} export: {node.Name} ({node.Key}). Run a full uSync export on the previous build.");

        // A release file at its existing path is overwritten in place. Only obsolete paths need deletion.
        var remove = removed.Except(install.Values, StringComparer.Ordinal).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new Plan(problems.ToArray(), remove, keep, install) {
            Library = library.ToArray(), Preserved = [.. retainedItems.Select(f => f.Key).Distinct()],
        };
    }

    internal static void Stage(string workingFolder, Release release, Plan plan, IEnumerable<ISyncLegacyMigrator>? migrators = null)
    {
        if (plan.Problems.Length != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, plan.Problems));
        Directory.CreateDirectory(workingFolder);
        foreach (var path in plan.Remove) File.Delete(Path.Combine(workingFolder, path));
        foreach (var file in release.Files)
            if (plan.Install.TryGetValue(Identity(file.Item), out var path)) WriteXml(workingFolder, path, file.Xml);
        var marker = Path.Combine(workingFolder, "usync.config");
        if (MajorVersion(marker) is { } version && version < 19)
        {
            MoveToSingleEditors(workingFolder, version, migrators ?? []);
            File.Delete(marker);
        }
        if (!File.Exists(marker)) CopyMissing(marker, () => new MemoryStream(release.Marker, writable: false));
    }

    private static int? MajorVersion(string marker)
        => File.Exists(marker) && Version.TryParse((string?)XElement.Load(marker).Attribute("version"), out var version) ? version.Major : null;

    /// <summary>
    /// Umbraco 18 saves some pickers and dropdowns that hold one value without saying so, and 19 reads them as holding many.
    /// uSync's import cannot tell, but its migrators can, because they know which version wrote the files. The migrators that
    /// also rewrite values are left out: they replace an editor that still works.
    /// </summary>
    private static void MoveToSingleEditors(string workingFolder, int version, IEnumerable<ISyncLegacyMigrator> migrators)
    {
        var folder = Path.Combine(workingFolder, "DataTypes");
        if (!Directory.Exists(folder)) return;
        foreach (var file in SafeFiles(folder).Where(file => file.EndsWith(".config", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            var xml = XElement.Load(file);
            if (migrators.FirstOrDefault(migrator => !migrator.MigratesValues && migrator.AppliesTo(xml, version))?.MigrateDataType(xml) is not null)
                WriteXml(folder, Path.GetRelativePath(folder, file), xml);
        }
    }
}
