using System.Diagnostics;
using Xunit;

namespace UmbracoAppHost.Tests;

public sealed class LedgerHistoryTests
{
    [Fact]
    public void Committed_ledger_lines_remain_in_order()
    {
        var executable = OperatingSystem.IsWindows() ? "git.exe" : "git";
        var git = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(dir => Path.Combine(dir.Trim('"'), executable)).FirstOrDefault(File.Exists);
        var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GitHubDesktop");
        if (git is null && Directory.Exists(desktop))
            git = Directory.EnumerateDirectories(desktop, "app-*").Select(dir => Path.Combine(dir, "resources", "app", "git", "cmd", "git.exe"))
                .Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        Assert.SkipWhen(git is null, "Git and GitHub Desktop are unavailable.");
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !Directory.Exists(Path.Combine(repo.FullName, ".git")) && !File.Exists(Path.Combine(repo.FullName, ".git"))) repo = repo.Parent;
        Assert.NotNull(repo);

        string[] Git(params string[] arguments)
        {
            var start = new ProcessStartInfo(git!) { WorkingDirectory = repo.FullName, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            using var reader = new StringReader(output);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line) lines.Add(line);
            return lines.ToArray();
        }
        var plugins = Directory.EnumerateDirectories(Path.Combine(repo.FullName, "plugins"))
            .Select(dir => Path.Combine(dir, "src", "usync-ledger.jsonl")).Where(File.Exists)
            .Select(file => Path.GetRelativePath(repo.FullName, file).Replace('\\', '/')).ToArray();
        string[] paths = ["Migrations/usync-ledger.jsonl", .. plugins];
        var union = paths.SelectMany(path => File.ReadAllLines(Path.Combine(repo.FullName, path))).ToHashSet(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var current = File.ReadAllLines(Path.Combine(repo.FullName, path));
            foreach (var revision in Git("log", "--format=%H", "--diff-filter=AM", "--", path))
            {
                var previous = Git("show", revision + ":" + path);
                if (path == "Migrations/usync-ledger.jsonl") Assert.All(previous, line => Assert.Contains(line, union));
                else Assert.True(current.Take(previous.Length).SequenceEqual(previous), $"Keep every line of {path} from {revision}.");
            }
        }
    }
}
