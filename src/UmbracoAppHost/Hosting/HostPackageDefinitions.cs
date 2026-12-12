using UmbracoAppHost.Themes;
using System.Reflection;
using System.Xml.Linq;
using AurorisNet.AppBlocks.Setup;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// Supplies AppHost's saved CMS definitions to the native Umbraco package installer. A library registered without an
/// embedded file manifest fails the installation, so uSync never imports over definitions that were not installed.
/// </summary>
internal sealed record HostPackageDefinitions(ThemeLibrary Library) : PackageDefinitions(Library.Assembly)
{
    internal HostPackageDefinitions(Assembly assembly) : this(new ThemeLibrary(assembly)) { }
    public override string Id => Library.Name;

    public override IEnumerable<string> Files() => new[] { "DataTypes", "ContentTypes" }.SelectMany(kind =>
        Library.RequiredFiles.GetDirectoryContents("Schema/" + kind).Where(file => !file.IsDirectory).Select(file => kind + "/" + file.Name));

    internal IEnumerable<XElement> Exports(string kind)
    {
        foreach (var file in Library.RequiredFiles.GetDirectoryContents("Schema/" + kind).Where(file => !file.IsDirectory).OrderBy(file => file.Name, StringComparer.Ordinal))
        {
            using var stream = file.CreateReadStream();
            yield return XElement.Load(stream);
        }
    }

    public override IEnumerable<XElement> Definitions(string kind) => Exports(kind).Select(ToPackageDefinition);

    private static XElement ToPackageDefinition(XElement item)
    {
        if (item.Attribute("Key") is null) return item; // An assembly may already ship native Umbraco schema.
        var info = item.Element("Info")!;
        if (item.Name == "DataType")
            return new XElement("DataType", new XAttribute("Definition", item.Attribute("Key")!.Value),
                new XAttribute("Name", info.Element("Name")!.Value), new XAttribute("Id", info.Element("EditorAlias")!.Value),
                new XAttribute("EditorUiAlias", (string?)info.Element("EditorUIAlias") ?? ""),
                new XAttribute("Folders", (string?)info.Element("Folder") ?? ""),
                new XAttribute("Configuration", (string?)item.Element("Config") ?? "{}"));

        var type = new XElement("DocumentType", new XAttribute("Folders", (string?)info.Element("Folder") ?? ""), item.Elements());
        var nativeInfo = type.Element("Info")!;
        nativeInfo.Element("Folder")?.Remove();
        if ((Guid?)nativeInfo.Element("ListView") == Guid.Empty) nativeInfo.Element("ListView")!.Remove();
        nativeInfo.AddFirst(new XElement("Key", item.Attribute("Key")!.Value), new XElement("Alias", item.Attribute("Alias")!.Value));
        foreach (var child in type.Element("Structure")!.Elements()) child.Name = "DocumentType";
        return type;
    }
}
