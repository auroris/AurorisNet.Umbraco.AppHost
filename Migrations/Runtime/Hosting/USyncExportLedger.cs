using System.Text.Json;

namespace UmbracoAppHost.Hosting;

/// <summary>The identities AppHost has shipped since it started tracking its uSync export.</summary>
internal static class USyncExportLedger
{
    /// <summary>For a language, Alias is its ISO code. For all other items, Key is the uSync identity.</summary>
    internal sealed record Entry(string Kind, Guid Key, string Alias, string FirstRelease, bool Rc1TemplateAlias = false);

    public static IReadOnlyList<Entry> AppHost { get; } = ReadAppHost();

    private static IReadOnlyList<Entry> ReadAppHost()
    {
        const string name = "UmbracoAppHost.Hosting.usync-ledger.jsonl";
        using var stream = typeof(USyncExportLedger).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException($"Missing embedded AppHost export ledger {name}.");
        using var reader = new StreamReader(stream);
        var items = new List<Entry>();
        while (reader.ReadLine() is { } line)
            items.Add(JsonSerializer.Deserialize<Entry>(line) ?? throw new InvalidDataException($"Empty ledger entry in {name}."));
        return items.AsReadOnly();
    }
}
