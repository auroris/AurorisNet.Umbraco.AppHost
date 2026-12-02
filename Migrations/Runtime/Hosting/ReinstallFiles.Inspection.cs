using System.Data;
using System.Data.Common;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Umbraco.Cms.Core.Models;
using File = System.IO.File;

namespace UmbracoAppHost.Hosting;

internal static partial class ReinstallFiles
{
    internal sealed record MoveAside(Guid Key, string File, Guid TypeKey, string TypeAlias);
    [JsonConverter(typeof(JsonStringEnumConverter<LibraryChange>))]
    internal enum LibraryChange { Added, Changed, Retired, Unchanged }
    internal sealed record LibraryItem(Guid Key, string Alias, LibraryChange Change, bool ExistsOnSite);
    internal sealed record Plan(string[] Problems, string[] Remove, string[] Keep, Dictionary<string, string> Install,
        Guid[] ShippedKeys, Guid[] RecycleKeys, MoveAside[] SetAside, Dictionary<Guid, Guid> OriginalParents)
    {
        public LibraryItem[] Library { get; init; } = [];
        public Guid[] SetAsideKeys => SetAside.Select(f => f.Key).ToArray();
    }

    private sealed record Node(Guid Key, string Name, string Kind, Guid? Parent, Guid Type, string TypeAlias);
    private sealed record Working(string Path, string Kind, string Alias, Guid Key, string? Marker);

    internal static async Task<Plan> InspectAsync(DbConnection db, string workingFolder, Release release,
        Manifest? previous, CancellationToken ct)
    {
        var open = db.State == ConnectionState.Closed;
        if (open) await db.OpenAsync(ct);
        try
        {
            var owned = new HashSet<Guid>();
            await using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT [key] FROM umbracoKeyValue WHERE [key] LIKE 'AppBlocks:OwnedNode:%' OR [key] LIKE 'AppBlocks:Definition:%'";
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                {
                    var key = rows.GetString(0);
                    if (Guid.TryParse(key.AsSpan(key.LastIndexOf(':') + 1), out var id)) owned.Add(id);
                }
            }
            var nodes = new List<Node>();
            await using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT n.uniqueId, n.text, n.nodeObjectType, p.uniqueId, t.uniqueId, ct.alias
                    FROM umbracoNode n
                    JOIN umbracoContent c ON c.nodeId=n.id
                    JOIN cmsContentType ct ON ct.nodeId=c.contentTypeId
                    JOIN umbracoNode t ON t.id=ct.nodeId
                    LEFT JOIN umbracoNode p ON p.id=n.parentId AND p.id>0
                    WHERE n.trashed=0 AND n.id>0
                    """;
                var kinds = new Dictionary<Guid, string> {
                    [UmbracoObjectTypes.Document.GetGuid()] = "Content", [UmbracoObjectTypes.Media.GetGuid()] = "Media",
                    [UmbracoObjectTypes.Element.GetGuid()] = "Element" };
                await using var rows = await cmd.ExecuteReaderAsync(ct);
                while (await rows.ReadAsync(ct))
                    if (kinds.TryGetValue(rows.GetGuid(2), out var kind))
                        nodes.Add(new Node(rows.GetGuid(0), rows.GetString(1), kind, rows.IsDBNull(3) ? null : rows.GetGuid(3),
                            rows.GetGuid(4), rows.GetString(5)));
            }
            return Inspect(workingFolder, release, previous, nodes, owned);
        }
        finally { if (open) await db.CloseAsync(); }
    }

    private static Plan Inspect(string workingFolder, Release release, Manifest? previous, List<Node> nodes, HashSet<Guid> owned)
    {
        var problems = new List<string>();
        var registered = release.Manifest.RegisteredKeys.Concat(previous?.RegisteredKeys ?? []).Concat(owned).ToHashSet();
        var languages = release.Manifest.RegisteredLanguages.Concat(previous?.RegisteredLanguages ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = nodes.ToDictionary(n => n.Key);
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
            library.Add(new(key, (next ?? prior)!.Alias, change, existing.ContainsKey(key)));
        }
        var sameLibrary = library.Where(i => i.Change == LibraryChange.Unchanged).Select(i => i.Key).ToHashSet();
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
                registered.Add(key);
        }
        var real = working.Where(f => f.Marker is null).ToLookup(f => f.Key);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var declaredTypes = release.Manifest.Items.Where(i => i.Kind == "ContentType").Select(i => i.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in working)
        {
            var shipped = file.Path.StartsWith("Languages/", StringComparison.OrdinalIgnoreCase) ? languages.Contains(file.Alias) : registered.Contains(file.Key);
            var preserve = !shipped || sameLibrary.Contains(file.Key) && existing.ContainsKey(file.Key);
            if (!preserve) removed.Add(file.Path);
            else if (file.Marker is null && file.Kind == "ContentType") declaredTypes.Add(file.Alias);
            else if (file.Marker is "Delete" && existing.ContainsKey(file.Key))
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
        var incoming = release.Files.Select(f => f.Item.Key).ToHashSet();
        foreach (var file in release.Files.Where(f => !sameLibrary.Contains(f.Item.Key)))
        {
            var path = Available(file.Path, file.Item.Key, used);
            used.Add(path);
            install[Identity(file.Item)] = path;
        }

        var aside = new List<MoveAside>();
        foreach (var node in nodes.Where(n => !registered.Contains(n.Key) || sameLibrary.Contains(n.Key)))
        {
            var file = real[node.Key].FirstOrDefault(f => f.Kind == node.Kind);
            if (file is null)
            {
                problems.Add($"Missing {node.Kind} export: {node.Name} ({node.Key}). Run a full uSync export on the previous build.");
                continue;
            }
            if (node.Kind == "Content" && registered.Contains(node.Type) && !declaredTypes.Contains(node.TypeAlias))
                aside.Add(new MoveAside(node.Key, file.Path, node.Type, node.TypeAlias));
        }
        var absent = aside.Select(f => f.Key).ToHashSet();
        foreach (var node in nodes)
            if (registered.Contains(node.Key) && !incoming.Contains(node.Key) && !owned.Contains(node.Key)) absent.Add(node.Key);
        var recycle = nodes.Where(n => n.Kind == "Content" && !registered.Contains(n.Key) && !absent.Contains(n.Key)
            && n.Parent is { } parent && absent.Contains(parent)).Select(n => n.Key).ToArray();
        return new Plan(problems.ToArray(), removed.Order(StringComparer.OrdinalIgnoreCase).ToArray(), keep, install,
            registered.Order().ToArray(), recycle, aside.ToArray(), nodes.Where(n => n.Kind == "Content" && n.Parent.HasValue && !registered.Contains(n.Key) && !absent.Contains(n.Key))
                .ToDictionary(n => n.Key, n => n.Parent!.Value)) { Library = library.ToArray() };
    }

    internal static void Stage(string sourceWorking, string emptyTarget, Release release, Plan plan)
    {
        if (plan.Problems.Length != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, plan.Problems));
        Directory.CreateDirectory(emptyTarget);
        if (Directory.EnumerateFileSystemEntries(emptyTarget).Any()) throw new IOException($"Expected an empty uSync staging folder: {emptyTarget}.");
        foreach (var path in plan.Keep)
        {
            var destination = Path.Combine(emptyTarget, path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(sourceWorking, path), destination);
        }
        foreach (var file in release.Files)
            if (plan.Install.TryGetValue(Identity(file.Item), out var path)) WriteXml(emptyTarget, path, file.Xml);
        var marker = Path.Combine(emptyTarget, "usync.config");
        if (!File.Exists(marker)) File.WriteAllBytes(marker, release.Marker);
    }
}
