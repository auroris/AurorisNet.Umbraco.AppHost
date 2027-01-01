using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// Copies a site, running or stopped, into a folder that can be put back as it is, and checks such a copy. The host runs
/// it in place of the site when its command line has <see cref="BackupArgument"/> or <see cref="VerifyArgument"/>, which
/// is how backup-site.ps1 calls it. SQLite files go through SQLite's own backup, because a plain copy of a file in use
/// can miss what is still in its write-ahead log.
/// </summary>
internal static class SiteBackup
{
    internal const string BackupArgument = "apphost-backup", VerifyArgument = "apphost-verify-backup", KeepArgument = "apphost-backup-keep";
    /// <summary>Further files and folders of the site, outside its instance folder, that a backup takes along.</summary>
    internal const string IncludeSetting = "UmbracoAppHost:Backup:Include";
    private const string ManifestFile = "backup.json", Partial = ".partial";
    private static readonly byte[] SqliteHeader = "SQLite format 3\0"u8.ToArray();
    private static readonly string[] InstanceSkips = [".apphost/backups", ".apphost/database-backups", ".apphost/preparing-update", ".apphost/run.lock", ".apphost/run.owner.json", "data/logs"];
    private static readonly string[] ApplicationSkips = ["umbraco/Logs", "umbraco/Data/TEMP"];

    internal sealed record Entry(string Sha256, long Size, bool Sqlite);
    internal sealed record Manifest(int SchemaVersion, DateTimeOffset CreatedUtc, string InstanceRoot, string ApplicationRoot,
        Dictionary<string, string> Included, string[] NotIncluded, Dictionary<string, Entry> Files);

    /// <summary>Handles a backup command and returns its exit code, or null when the command line starts the site.</summary>
    internal static int? Run(string[] args, TextWriter output, TextWriter errors)
    {
        var command = new ConfigurationBuilder().AddCommandLine(args).Build();
        var destination = command[BackupArgument];
        var verify = command[VerifyArgument];
        if (destination is null && verify is null) return null;
        try
        {
            if (verify is not null)
            {
                var problems = Verify(Path.GetFullPath(verify));
                foreach (var problem in problems) errors.WriteLine(problem);
                if (problems.Count > 0) return 1;
                output.WriteLine($"The backup in {Path.GetFullPath(verify)} is complete and its databases are sound.");
                return 0;
            }
            var application = File.Exists("appsettings.json") ? Directory.GetCurrentDirectory() : AppContext.BaseDirectory;
            var environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? "Production";
            IConfigurationRoot Settings(string? instance)
            {
                var builder = new ConfigurationBuilder().SetBasePath(application);
                if (instance is not null) builder.AddJsonFile(new Microsoft.Extensions.FileProviders.PhysicalFileProvider(instance), "instance.json", optional: true, reloadOnChange: false);
                return builder.AddJsonFile("appsettings.json", optional: true).AddJsonFile($"appsettings.{environment}.json", optional: true)
                    .AddEnvironmentVariables().AddCommandLine(args).Build();
            }
            var root = InstanceConfiguration.ResolveInstanceRoot(Settings(null)["InstanceRoot"], application);
            var folder = Create(root, application, Path.GetFullPath(destination!), Settings(root), DateTimeOffset.UtcNow, command.GetValue(KeepArgument, 0), output);
            output.WriteLine($"Backed up the site to {folder}.");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or JsonException or SqliteException)
        {
            errors.WriteLine($"The backup failed. {error.Message}");
            return 1;
        }
    }

    internal static string Create(string instanceRoot, string applicationRoot, string destination, IConfiguration settings, DateTimeOffset now, int keep, TextWriter output)
    {
        instanceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(instanceRoot));
        applicationRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationRoot));
        if (!File.Exists(Path.Combine(instanceRoot, "instance.json")))
            throw new InvalidOperationException($"{instanceRoot} is not the instance folder of a site, because it has no instance.json.");
        if (Directory.Exists(Path.Combine(instanceRoot, ".apphost", "pending-update")))
            throw new InvalidOperationException("An application update was interrupted. Run update-site.ps1 again before backing up the site.");
        var site = Path.GetFileName(instanceRoot);
        // Sites that keep their data beside the application in a folder of one name would otherwise share backup names.
        if (site.Equals("instance", StringComparison.OrdinalIgnoreCase)) site = Path.GetFileName(Path.GetDirectoryName(instanceRoot)) ?? site;
        var target = Path.Combine(destination, $"{site}-{now.UtcDateTime:yyyyMMdd-HHmmss}");
        if (Directory.Exists(target)) throw new InvalidOperationException($"{target} exists already.");
        var work = target + Partial;
        var files = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var included = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            Copy(instanceRoot, Path.Combine(work, "instance"), "instance", InstanceSkips, [applicationRoot, destination], files);
            Copy(applicationRoot, Path.Combine(work, "app"), "app", ApplicationSkips, [instanceRoot, destination], files);
            var number = 0;
            foreach (var extra in settings.GetSection(IncludeSetting).Get<string[]>() ?? [])
            {
                var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extra, instanceRoot));
                if (!Directory.Exists(source) && !File.Exists(source)) throw new InvalidOperationException($"{IncludeSetting} names {source}, which does not exist.");
                var name = $"included/{++number}-{Path.GetFileName(source)}";
                included[name] = source;
                if (File.Exists(source)) CopyFile(source, Path.Combine(work, name), name, files);
                else Copy(source, Path.Combine(work, name), name, [], [destination], files);
            }
            var outside = OtherDatabases(settings, instanceRoot, included.Values);
            foreach (var database in outside) output.WriteLine($"Not in this backup: {database}");
            File.WriteAllText(Path.Combine(work, ManifestFile), JsonSerializer.Serialize(
                new Manifest(1, now, instanceRoot, applicationRoot, included, outside, files), new JsonSerializerOptions { WriteIndented = true }));
            if (Verify(work) is { Count: > 0 } problems)
                throw new InvalidDataException(string.Join(Environment.NewLine, problems));
            Directory.Move(work, target);
        }
        catch
        {
            if (Directory.Exists(work)) Directory.Delete(work, true);
            throw;
        }
        if (keep > 0)
            foreach (var old in Directory.EnumerateDirectories(destination, site + "-*")
                .Where(path => Regex.IsMatch(Path.GetFileName(path)[(site.Length + 1)..], @"^\d{8}-\d{6}$") && File.Exists(Path.Combine(path, ManifestFile)))
                .OrderDescending(StringComparer.Ordinal).Skip(keep).ToArray())
                Directory.Delete(old, true);
        return target;
    }

    /// <summary>What is missing from a backup, changed since it was made or damaged in its databases.</summary>
    internal static List<string> Verify(string folder)
    {
        var path = Path.Combine(folder, ManifestFile);
        if (!File.Exists(path)) return [$"{folder} is not a finished backup, because it has no {ManifestFile}."];
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path)) ?? throw new InvalidDataException($"{path} is empty.");
        var problems = new List<string>();
        foreach (var (name, entry) in manifest.Files)
        {
            var file = Path.GetFullPath(Path.Combine(folder, name));
            if (!Inside(file, folder)) { problems.Add($"{name} lies outside the backup."); continue; }
            if (!File.Exists(file)) { problems.Add($"{name} is missing."); continue; }
            if (Hash(file) != entry.Sha256) { problems.Add($"{name} has changed since the backup."); continue; }
            if (entry.Sqlite && Damage(file) is { } damage) problems.Add($"{name} is damaged: {damage}");
        }
        return problems;
    }

    private static void Copy(string source, string target, string name, string[] skips, string[] otherRoots, Dictionary<string, Entry> files)
    {
        Directory.CreateDirectory(target);
        var pending = new Stack<string>([source]);
        while (pending.TryPop(out var folder))
        {
            foreach (var child in Directory.EnumerateDirectories(folder))
            {
                // A link can lead outside the site or back into it.
                if (Skipped(child) || otherRoots.Contains(child, PathComparer) || new DirectoryInfo(child).LinkTarget is not null) continue;
                Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, child)));
                pending.Push(child);
            }
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                if (Skipped(file)) continue;
                var relative = Path.GetRelativePath(source, file);
                CopyFile(file, Path.Combine(target, relative), name + "/" + relative.Replace('\\', '/'), files);
            }
        }
        bool Skipped(string path) => skips.Contains(Path.GetRelativePath(source, path).Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
    }

    private static void CopyFile(string source, string target, string name, Dictionary<string, Entry> files)
    {
        // SQLite's own files beside a database belong to that database's backup.
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            if (source.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && IsSqlite(source[..^suffix.Length])) return;
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var sqlite = IsSqlite(source);
        try
        {
            if (sqlite)
            {
                using var from = Open(source, SqliteOpenMode.ReadWrite);
                using var to = Open(target, SqliteOpenMode.ReadWriteCreate);
                from.BackupDatabase(to);
            }
            else
            {
                using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
                from.CopyTo(to);
            }
        }
        // The site can delete a temporary file between the listing and the copy.
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException && !File.Exists(source)) { return; }
        files[name] = new(Hash(target), new FileInfo(target).Length, sqlite);

        static SqliteConnection Open(string path, SqliteOpenMode mode)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }
    }

    private static bool IsSqlite(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[SqliteHeader.Length];
            return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length && header.AsSpan().SequenceEqual(SqliteHeader);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static string? Damage(string path)
    {
        try
        {
            // Opened as immutable, the check leaves no files behind and changes none.
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder {
                DataSource = new Uri(path).AbsoluteUri + "?immutable=1", Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA integrity_check(1)";
            var answer = command.ExecuteScalar() as string;
            return answer == "ok" ? null : answer ?? "no answer";
        }
        catch (SqliteException error) { return error.Message; }
    }

    /// <summary>The databases this backup does not hold, each as a line for the operator.</summary>
    private static string[] OtherDatabases(IConfiguration settings, string instanceRoot, IEnumerable<string> included)
    {
        string[] held = [instanceRoot, .. included];
        var lines = new List<string>();
        foreach (var entry in settings.GetSection("ConnectionStrings").GetChildren())
        {
            if (entry.Key.EndsWith("_ProviderName", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(entry.Value)) continue;
            if (SqliteFile(entry.Value, settings[$"ConnectionStrings:{entry.Key}_ProviderName"]) is not { } file)
                lines.Add($"the database of connection {entry.Key}. Back it up with its server's own tools.");
            else if (Path.GetFullPath(file, instanceRoot) is var path && !held.Any(folder => path.Equals(folder, StringComparison.OrdinalIgnoreCase) || Inside(path, folder)))
                lines.Add($"the SQLite file of connection {entry.Key}, {path}. Add it to {IncludeSetting}.");
        }
        return [.. lines.Order(StringComparer.Ordinal)];
    }

    private static string? SqliteFile(string connection, string? provider)
    {
        if (provider is not null && !provider.Contains("sqlite", StringComparison.OrdinalIgnoreCase)) return null;
        try { return new SqliteConnectionStringBuilder(connection).DataSource is { Length: > 0 } file && (provider is not null || Path.HasExtension(file)) ? file : null; }
        catch (ArgumentException) { return null; }
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static bool Inside(string path, string root)
        => path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
