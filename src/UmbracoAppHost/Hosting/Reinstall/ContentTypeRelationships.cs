using System.Xml.Linq;
using Microsoft.Extensions.FileProviders;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Hosting;

/// <summary>Children, templates and compositions that a library adds to another package's content type, before uSync merges host overrides.</summary>
internal sealed class ContentTypeRelationships
{
    private readonly Dictionary<Guid, List<XElement>> byContentType = [];

    internal static ContentTypeRelationships Read(IEnumerable<ThemeLibrary> libraries)
    {
        var result = new ContentTypeRelationships();
        foreach (var owner in libraries.Distinct().Where(a => a.Has("Relationships")))
        {
            var files = owner.Files.GetDirectoryContents("Relationships/ContentTypes");
            foreach (var file in files.Where(f => !f.IsDirectory && f.Name.EndsWith(".config", StringComparison.OrdinalIgnoreCase)))
            {
                using var stream = file.CreateReadStream();
                var fragment = XElement.Load(stream);
                if (!result.TryAdd(fragment)) throw new InvalidDataException($"Invalid content type relationship in {owner.Name}/{file.Name}.");
            }
        }
        return result;
    }

    internal static ContentTypeRelationships Of(XElement fragment)
    {
        var result = new ContentTypeRelationships();
        return result.TryAdd(fragment) ? result : throw new InvalidDataException("Invalid content type relationship.");
    }

    private bool TryAdd(XElement fragment)
    {
        if (fragment.Name != "ContentType" || !Guid.TryParse((string?)fragment.Attribute("Key"), out var key)) return false;
        if (!byContentType.TryGetValue(key, out var list)) byContentType[key] = list = [];
        list.Add(fragment);
        return true;
    }

    internal XElement Apply(XElement source)
    {
        if (source.Name != "ContentType" || !Guid.TryParse((string?)source.Attribute("Key"), out var key)
            || !byContentType.TryGetValue(key, out var fragments)) return source;

        var result = new XElement(source);
        foreach (var fragment in fragments)
        {
            AddEntries(result.Element("Structure"), fragment.Element("Structure"), "ContentType");
            AddEntries(result.Element("Info")?.Element("AllowedTemplates"), fragment.Element("Info")?.Element("AllowedTemplates"), "Template");
            AddEntries(result.Element("Info")?.Element("Compositions"), fragment.Element("Info")?.Element("Compositions"), "Composition");
        }
        return result;
    }

    private static void AddEntries(XElement? target, XElement? additions, XName element)
    {
        if (additions is null) return;
        if (target is null) throw new InvalidDataException($"Content type export has no {additions.Name} for its registered relationships.");
        foreach (var entry in additions.Elements(element))
        {
            var id = (Guid)entry.Attribute("Key")!;
            var existing = target.Elements(element).SingleOrDefault(e => (Guid)e.Attribute("Key")! == id);
            if (existing is null) target.Add(new XElement(entry));
            else if (!XNode.DeepEquals(existing, entry)) throw new InvalidDataException($"Conflicting {element} relationship for {id}.");
        }
    }

    internal Stream Open(IFileInfo file, string directory)
    {
        var stream = file.CreateReadStream();
        if (byContentType.Count == 0 || !(directory + "/").StartsWith("/ContentTypes/", StringComparison.OrdinalIgnoreCase)) return stream;
        using (stream)
        {
            var source = XElement.Load(stream);
            var merged = Apply(source);
            if (ReferenceEquals(source, merged)) return file.CreateReadStream();
            var output = new MemoryStream();
            merged.Save(output);
            output.Position = 0;
            return output;
        }
    }
}
