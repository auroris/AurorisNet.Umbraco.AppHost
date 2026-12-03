using System.Security.Cryptography;

namespace UmbracoAppHost.Hosting;

/// <summary>Identifies build output copied to the host export, leaving edits at those paths as host overrides.</summary>
internal sealed class GeneratedExport
{
    private readonly string root;
    private readonly Dictionary<string, string> hashes = new(StringComparer.OrdinalIgnoreCase);

    private GeneratedExport(string root) => this.root = root;

    internal static GeneratedExport Read(string root)
    {
        var result = new GeneratedExport(root);
        foreach (var inventory in Directory.EnumerateFiles(root, ".apphost-*.files"))
        {
            foreach (var line in File.ReadLines(inventory))
            {
                var split = line.IndexOf('\t');
                if (split != 64 || line.Length <= split + 1 || !line[..split].All(Uri.IsHexDigit))
                    throw new InvalidDataException($"Invalid uSync file entry in {inventory}.");
                var relative = line[(split + 1)..].Replace('\\', '/');
                if (!result.hashes.TryAdd(relative, line[..split]))
                    throw new InvalidDataException($"Multiple uSync inventories list {relative}.");
            }
        }
        return result;
    }

    internal bool IsUnchanged(string path)
    {
        if (!hashes.TryGetValue(Path.GetRelativePath(root, path).Replace('\\', '/'), out var expected)) return false;
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }
}
