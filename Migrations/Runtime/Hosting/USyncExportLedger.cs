using System.Reflection;
using System.Text.Json;

namespace UmbracoAppHost.Hosting;

/// <summary>The identities AppHost has shipped since it started tracking its uSync export.</summary>
internal static class USyncExportLedger
{
    /// <summary>For a language, Alias is its ISO code. For all other items, Key is the uSync identity.</summary>
    internal sealed record Entry(string Kind, Guid Key, string Alias, string FirstRelease, bool Rc1TemplateAlias = false);

    public static IReadOnlyList<Entry> Read(Assembly assembly)
    {
        var items = new List<Entry>();
        foreach (var name in assembly.GetManifestResourceNames().Where(name => name == "usync-ledger.jsonl" || name.EndsWith(".usync-ledger.jsonl", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            while (reader.ReadLine() is { } line)
                items.Add(JsonSerializer.Deserialize<Entry>(line) ?? throw new InvalidDataException($"Empty ledger entry in {name}."));
        }
        return items;
    }
}
