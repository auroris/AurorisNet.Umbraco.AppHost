using System.Security.Cryptography;
using System.Text.Json;
using AurorisNet.AppBlocks.Setup;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration.Json;

namespace UmbracoAppHost.Hosting;

/// <summary>The data and identity owned by one host, held exclusively until that host stops.</summary>
public sealed class AppHostInstance(string root, string settingsPath, FileStream lease) : IDisposable
{
    public string Root { get; } = root;
    public string SettingsPath { get; } = settingsPath;
    internal string? ManagedSqliteFile { get; set; }
    public void Dispose()
    {
        try { File.Delete(Path.Combine(Root, ".apphost", "run.owner.json")); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        lease.Dispose();
    }
}

internal static class InstanceConfiguration
{
    private const int DefaultLockTimeoutSeconds = 3;

    public static AppHostInstance Apply(WebApplicationBuilder builder, AppHostStartupReport? report = null,
        Action<WebApplicationBuilder, AppHostStartupReport>? checkNewInstallation = null)
    {
        report ??= new AppHostStartupReport();
        var defaults = new ManagedSiteDefaults();
        defaults.Add(typeof(InstanceConfiguration).Assembly, "UmbracoAppHost.Hosting.defaults.json", required: true);
        builder.Configuration.Sources.Insert(0, defaults);

        var root = ResolveInstanceRoot(builder.Configuration["InstanceRoot"], builder.Environment.ContentRootPath);
        var state = Path.Combine(root, ".apphost");
        var settingsPath = Path.Combine(root, "instance.json");
        // new-site.ps1 ships empty data and media directories. App_Data is created on the worker's first run.
        var newInstallation = checkNewInstallation is not null && IsMissing(Path.Combine(root, "data", "App_Data"));
        var lockTimeoutSeconds = Math.Clamp(builder.Configuration.GetValue("UmbracoAppHost:InstanceLockTimeoutSeconds", DefaultLockTimeoutSeconds), 0, 60);
        FileStream lease;
        try { lease = AcquireLease(state, TimeSpan.FromSeconds(lockTimeoutSeconds)); }
        catch (StartupFailure failure) when (newInstallation)
        {
            // A freshly unpacked site may have fully readable configuration and no write access.
            // Inspect its settings without creating anything or taking another process's lease.
            if (!IsMissing(settingsPath)) LoadSettings(builder, root, settingsPath, create: false);
            checkNewInstallation!(builder, report!);
            if (failure.InnerException is UnauthorizedAccessException)
            {
                if (IsMissing(settingsPath)) CheckWritableDirectory(root, "the instance folder where AppHost creates instance.json", report!);
                foreach (var name in new[] { "data", "media" })
                    CheckWritableDirectory(Path.Combine(root, name), $"the {name} folder", report!);
                if (!builder.Configuration.GetValue<bool>("UmbracoAppHost:Upgrade:ReportOnly"))
                    CheckWritableDirectory(Path.Combine(root, "uSync"), "the uSync folder", report!);
                CheckWritableDirectory(Path.Combine(root, "data", "templates", "Views"), "the instance Views folder", report!);
            }
            throw;
        }

        try
        {
            if (Directory.Exists(Path.Combine(state, "pending-update")))
            {
                var problem = new AppHostStartupProblem("An application update was interrupted.",
                    "Stop the site, run update-site.ps1 again for this instance, then start the site.");
                throw new StartupFailure(problem, $"{problem.Description} {problem.Remedy} Instance: '{root}'.");
            }
            var needsSettings = newInstallation && IsMissing(settingsPath);
            if (needsSettings) checkNewInstallation!(builder, report!);
            LoadSettings(builder, root, settingsPath);
            if (newInstallation && !needsSettings) checkNewInstallation!(builder, report!);
            var instance = new AppHostInstance(root, settingsPath, lease);
            SiteHosting.ApplyVirtualPath(builder.Configuration);
            var data = Path.Combine(root, "data");
            var media = Path.Combine(root, "media");
            var working = Path.Combine(root, "uSync");
            var keys = Path.Combine(data, "keys");
            // The coordinator checks the working export only after inspecting an existing site.
            foreach (var path in new[] { data, media, Path.Combine(data, "App_Data"), keys })
                CheckWritableDirectory(path, $"the {Path.GetFileName(path)} folder", report);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UmbracoAppHost:DataRoot"] = data,
                // AppBlocks keeps its files here too. A host that configured its own folder keeps it.
                ["AppBlocks:DataRoot"] = builder.Configuration["AppBlocks:DataRoot"] ?? data,
                ["Umbraco:CMS:Global:UmbracoMediaPhysicalRootPath"] = media,
                // An update replaces the application folder, and its logs would go with it.
                ["Umbraco:CMS:Logging:Directory"] = builder.Configuration["Umbraco:CMS:Logging:Directory"] ?? Path.Combine(data, "logs"),
                ["uSync:Settings:RootFolder"] = USyncRootFolder(working, builder.Environment.ContentRootPath),
            });
            var database = Path.Combine(data, "Umbraco.sqlite.db");
            var managedDatabase = string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("umbracoDbDSN"));
            if (managedDatabase)
            {
                instance.ManagedSqliteFile = database;
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:umbracoDbDSN"] = new SqliteConnectionStringBuilder { DataSource = database, ForeignKeys = true, Pooling = true }.ToString(),
                    ["ConnectionStrings:umbracoDbDSN_ProviderName"] = "Microsoft.Data.Sqlite",
                });
            }
            var dp = builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keys))
                .SetApplicationName(builder.Configuration["Umbraco:CMS:Global:Id"]!);
            if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();
            // A factory makes the DI container own the lease and dispose it with the host.
            builder.Services.AddSingleton(_ => instance);
            return instance;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            lease.Dispose();
            throw StartupFailure.Storage("the instance state folder (.apphost)", state, error);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal static void WriteCaptureState(WebApplicationBuilder builder, AppHostInstance instance)
    {
        // The backoffice exports a grid with all currently installed contributions. Capture needs
        // their identities to keep optional blocks out of the grid owner's standalone definition.
        var allowances = builder.Services.Where(d => !d.IsKeyedService && d.ServiceType == typeof(BlockGridAllowance))
            .Select(d => d.ImplementationInstance).OfType<BlockGridAllowance>()
            .Select(a => new { a.DataType, a.DataTypeKey, a.ElementType }).Distinct();
        var state = Path.Combine(instance.Root, ".apphost");
        try
        {
            File.WriteAllText(Path.Combine(state, "runtime.json"), JsonSerializer.Serialize(new
            {
                projectRoot = builder.ProjectRoot(), managedDatabase = instance.ManagedSqliteFile is not null,
                uSyncRoot = Path.Combine(AppContext.BaseDirectory, "uSync"),
                hostExport = USyncFiles.HostExport(builder.Configuration, builder.Environment.ContentRootPath, Path.Combine(instance.Root, "uSync")),
                gridAllowances = allowances,
            }));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw StartupFailure.Storage("the instance state folder (.apphost)", state, error);
        }
    }

    /// <summary>
    /// uSync reads its folders relative to the content root and trims a leading <c>/</c>, so an absolute Unix path
    /// would name an empty folder under the content root. A relative path works on every platform. On Windows a
    /// folder on another drive stays absolute, and uSync accepts that there.
    /// </summary>
    internal static string USyncRootFolder(string folder, string contentRoot)
        => Path.GetRelativePath(contentRoot, folder).Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/') + "/";

    internal static string ResolveInstanceRoot(string? configured, string contentRoot)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured, contentRoot);
        var normalized = Path.GetFullPath(contentRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // Protect manual ZIP/copy-over-app upgrades where appsettings.json lost its explicit InstanceRoot.
        if (string.Equals(Path.GetFileName(normalized), "app", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(normalized) is { Length: > 0 } parent
            && (!IsMissing(Path.Combine(parent, "instance.json")) || !IsMissing(Path.Combine(parent, ".apphost", "instance.json"))))
            return parent;
        return Path.GetFullPath(Path.Combine("App_Data", "UmbracoAppHost"), contentRoot);
    }

    // File.Exists also returns false for access denied. An unreadable instance may have valid settings.
    private static bool IsMissing(string path)
    {
        try { File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static FileStream AcquireLease(string state, TimeSpan timeout)
    {
        var lockPath = Path.Combine(state, "run.lock");
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                Directory.CreateDirectory(state);
                var stream = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                WriteLeaseOwner(state);
                return stream;
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33
                || (!OperatingSystem.IsWindows() && (error.HResult & 0xffff) is 11 or 35))
            {
                if (DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(150);
                    continue;
                }
                var holder = DescribeLeaseOwner(state);
                var problem = new AppHostStartupProblem("Another process holds the site’s instance lock.",
                    "Let the running site, reset or update finish before starting this instance again. In IIS, disable Overlapped Recycling on the application pool so recycles wait for the previous worker to release the lock.");
                var detail = string.IsNullOrEmpty(holder)
                    ? $"{problem.Description} Instance state: '{state}'."
                    : $"{problem.Description} {holder} Instance state: '{state}'.";
                throw new StartupFailure(problem, detail, error);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw StartupFailure.Storage("the instance state folder (.apphost)", state, error);
            }
        }
    }

    private static void WriteLeaseOwner(string state)
    {
        try
        {
            using var current = System.Diagnostics.Process.GetCurrentProcess();
            var owner = JsonSerializer.Serialize(new
            {
                pid = current.Id,
                process = current.ProcessName,
                machine = Environment.MachineName,
                startedUtc = DateTimeOffset.UtcNow.ToString("O"),
            });
            File.WriteAllText(Path.Combine(state, "run.owner.json"), owner);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string? DescribeLeaseOwner(string state)
    {
        try
        {
            var path = Path.Combine(state, "run.owner.json");
            if (!File.Exists(path)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            var process = root.TryGetProperty("process", out var p) ? p.GetString() : null;
            var pid = root.TryGetProperty("pid", out var id) ? id.ToString() : null;
            var started = root.TryGetProperty("startedUtc", out var s) ? s.GetString() : null;
            if (string.IsNullOrWhiteSpace(process) && string.IsNullOrWhiteSpace(pid)) return null;
            return $"Last recorded lock owner: {process ?? "unknown"} (PID {pid ?? "?"}){(started is not null ? $" since {started}" : "")}.";
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (JsonException) { return null; }
    }

    internal static void CheckWritableDirectory(string path, string area, AppHostStartupReport report)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, Path.GetRandomFileName());
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1, FileOptions.DeleteOnClose))
                stream.WriteByte(1);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            report.Record(StartupFailure.Storage(area, path, error));
        }
    }

    private static void LoadSettings(WebApplicationBuilder builder, string root, string settingsPath, bool create = true)
    {
        try
        {
            if (create && IsMissing(settingsPath)) CreateSettings(root, settingsPath);
            // The host's appsettings, environment variables and command line retain precedence.
            builder.Configuration.Sources.Insert(1, new JsonConfigurationSource
            {
                Path = "instance.json",
                FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(root),
                Optional = false,
                ReloadOnChange = false,
            });
        }
        catch (InvalidDataException error)
        {
            var line = FindJsonLine(error);
            var location = line is > 0 ? $" near line {line}" : "";
            throw new StartupFailure(new("The instance settings could not be loaded.",
                $"Check instance.json{location} for invalid JSON (for example, an unescaped backslash in a connection string) or duplicate settings, then restart the site."), settingsPath, error);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new StartupFailure(new("AppHost could not read or initialize instance.json.",
                "Find the instance folder beside app. Give the site account Read access to an existing instance.json. For a fresh installation, allow the site account to create that file in the instance folder."), settingsPath, error);
        }
    }

    private static void CreateSettings(string root, string settingsPath)
    {
        var tempSettings = Path.Combine(root, Path.GetRandomFileName());
        try
        {
            using (var settingsFile = new FileStream(tempSettings, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(settingsFile, new
                {
                    UmbracoAppHost = new { RedirectToHttps = false },
                    Umbraco = new { CMS = new
                    {
                        Global = new { Id = Guid.NewGuid().ToString() },
                        Imaging = new { HMACSecretKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)) },
                        Unattended = new
                        {
                            InstallUnattended = true, UpgradeUnattended = true, UnattendedTelemetryLevel = "Minimal",
                            UnattendedUserName = "Administrator", UnattendedUserEmail = "admin@localhost.local",
                            UnattendedUserPassword = "Start!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(20)) + "a9",
                        },
                    } },
                }, new JsonSerializerOptions { WriteIndented = true });
            }
            File.Move(tempSettings, settingsPath);
        }
        finally { File.Delete(tempSettings); }
    }

    internal static long? FindJsonLine(Exception? error)
    {
        for (var current = error; current is not null; current = current.InnerException)
            if (current is JsonException json && json.LineNumber is { } line) return line + 1;
        return null;
    }
}
