using System.Diagnostics;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Extensions;
using UmbracoAppHost.Hosting;
using UmbracoAppHost.Themes;
using UmbracoAppHost.WebsiteTheme;
using uSync.BackOffice.Configuration;
using Xunit;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class SharedViewsTests
{
    [Fact]
    public void An_early_site_registration_overrides_the_packaged_plugin_views()
    {
        var plugin = new WebsiteThemePlugin();
        var site = new ThemeLibrary(typeof(IAppHostPlugin).Assembly);
        var packaged = new ThemeLibrary(plugin.GetType().Assembly);
        Assert.Equal([packaged, site], SharedViews.Ordered([site, packaged], [new AppHostPluginRegistration(plugin)]));
    }

    [Fact]
    public void Each_view_name_is_written_once_from_the_last_library_that_ships_it()
    {
        var root = Directory.CreateTempSubdirectory("apphost-shared-views-");
        try
        {
            static PhysicalFileProvider Library(string folder, params (string Name, string Text)[] views)
            {
                Directory.CreateDirectory(Path.Combine(folder, "Views"));
                foreach (var (name, text) in views) File.WriteAllText(Path.Combine(folder, "Views", name), text);
                return new PhysicalFileProvider(folder);
            }
            using var first = Library(Path.Combine(root.FullName, "first"), ("Shared.cshtml", "first"), ("OnlyFirst.cshtml", "only first"), ("_ViewImports.cshtml", "@using First"));
            using var second = Library(Path.Combine(root.FullName, "second"), ("Shared.cshtml", "second"), ("_ViewImports.cshtml", "@using Second"));
            var site = Path.Combine(root.FullName, "site");
            var views = Path.Combine(site, "Views");
            Directory.CreateDirectory(views);
            // A stale copy of the overridden view, the host's own imports and a view of the host's that no library ships.
            File.WriteAllText(Path.Combine(views, "Shared.cshtml"), "stale");
            File.WriteAllText(Path.Combine(views, "_ViewImports.cshtml"), "@using Host");
            File.WriteAllText(Path.Combine(views, "Own.cshtml"), "own");
            var environment = new Environment(site);
            var logger = new ListLogger();

            SharedViews.EnsureTemplates(environment, logger, [first, second]);
            Assert.Equal("second", File.ReadAllText(Path.Combine(views, "Shared.cshtml")));
            Assert.Equal("only first", File.ReadAllText(Path.Combine(views, "OnlyFirst.cshtml")));
            Assert.Equal("@using Host", File.ReadAllText(Path.Combine(views, "_ViewImports.cshtml")));
            Assert.Equal("own", File.ReadAllText(Path.Combine(views, "Own.cshtml")));
            // The overridden view was rewritten once, not once for each library that ships it.
            Assert.EndsWith(": Shared.cshtml.", Assert.Single(logger.Messages));

            var written = Directory.GetFiles(views).ToDictionary(path => path, File.GetLastWriteTimeUtc);
            foreach (var path in written.Keys) File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            SharedViews.EnsureTemplates(environment, logger, [first, second]);
            Assert.Single(logger.Messages);
            Assert.All(Directory.GetFiles(views), path => Assert.Equal(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(path)));
            Assert.Equal(written.Keys.Order(), Directory.GetFiles(views).Order());
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Options_resolution_and_configuration_reloads_do_not_trigger_filesystem_materialization()
    {
        var root = Directory.CreateTempSubdirectory("apphost-options-reload-");
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = root.FullName,
                ApplicationName = typeof(SharedViewsTests).Assembly.GetName().Name,
                EnvironmentName = "Production",
            });
            builder.Configuration[TestSite.RunnerAssemblyExclusionSetting] = "xunit.";
            builder.Configuration["uSync:Settings:RootFolder"] = "uSync/";
            builder.CreateUmbracoBuilder().AddBackOffice().AddWebsite().AddComposers()
                .AddUmbracoAppHost(builder.Configuration).Build();

            using var provider = builder.Services.BuildServiceProvider();
            var monitor = provider.GetRequiredService<IOptionsMonitor<uSyncSettings>>();

            // Resolving options and reloading configuration must not perform hidden disk writes.
            _ = monitor.CurrentValue;
            ((IConfigurationRoot)builder.Configuration).Reload();
            _ = monitor.CurrentValue;
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "Views")));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "uSync")));

            // Explicit startup materialization writes views and working uSync files once.
            var materializer = provider.GetRequiredService<StartupMaterializer>();
            materializer.EnsureInitialized();
            var importsPath = Path.Combine(root.FullName, "Views", "_ViewImports.cshtml");
            var layoutPath = Path.Combine(root.FullName, "Views", "WebsiteLayout.cshtml");
            var markerPath = Path.Combine(root.FullName, "uSync", "usync.config");
            Assert.True(File.Exists(importsPath));
            Assert.True(File.Exists(layoutPath));
            Assert.True(File.Exists(markerPath));

            var sentinel = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(layoutPath, sentinel);
            File.Delete(markerPath);

            // Subsequent config reloads and repeated EnsureInitialized calls are no-ops.
            ((IConfigurationRoot)builder.Configuration).Reload();
            _ = monitor.CurrentValue;
            materializer.EnsureInitialized();
            Assert.Equal(sentinel, File.GetLastWriteTimeUtc(layoutPath));
            Assert.False(File.Exists(markerPath));
        }
        finally
        {
            try { root.Delete(recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void Published_view_extraction_writes_downstream_theme_library_views_matching_startup_materialization()
    {
        var pwsh = new[] { "pwsh", "pwsh.exe" }.Select(name =>
        {
            try
            {
                using var probe = Process.Start(new ProcessStartInfo(name, "-NoProfile -Command exit 0") { CreateNoWindow = true, UseShellExecute = false });
                probe?.WaitForExit(5000);
                return probe?.ExitCode == 0 ? name : null;
            }
            catch { return null; }
        }).FirstOrDefault(found => found is not null);
        if (pwsh is null) return;

        var root = Directory.CreateTempSubdirectory("apphost-theme-extract-");
        try
        {
            var published = Directory.CreateDirectory(Path.Combine(root.FullName, "app")).FullName;
            File.Copy(typeof(WebsiteThemePlugin).Assembly.Location, Path.Combine(published, "UmbracoAppHost.WebsiteTheme.dll"));

            var customDllPath = Path.Combine(published, "CustomSiteIdentity.dll");
            EmitCustomThemeLibraryAssembly(
                customDllPath,
                ("WebsiteLayout.cshtml", "@* Custom downstream WebsiteLayout override *@\n<main>@RenderBody()</main>\n"),
                ("CustomThemeLayout.cshtml", "@* Custom downstream layout *@\n<div class=\"custom\">@RenderBody()</div>\n"));

            var repoRoot = FindRepositoryRoot();
            var readOwnersScript = Path.Combine(repoRoot, "deployment", "Read-ExportOwners.ps1");
            var extractScript = Path.Combine(root.FullName, "extract.ps1");
            File.WriteAllText(extractScript, $$"""
                $ErrorActionPreference = 'Stop'
                . '{{readOwnersScript.Replace("'", "''")}}'
                $published = '{{published.Replace("'", "''")}}'
                $views = Get-EmbeddedThemeViews $published 'HostSite.dll'
                $viewsDir = Join-Path $published 'Views'
                [IO.Directory]::CreateDirectory($viewsDir) | Out-Null
                foreach ($v in $views) {
                    [IO.File]::WriteAllBytes((Join-Path $viewsDir $v.Name), $v.Bytes)
                }
                """);

            using (var proc = Process.Start(new ProcessStartInfo(pwsh)
            {
                ArgumentList = { "-NoProfile", "-File", extractScript },
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            })!)
            {
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                Assert.True(proc.ExitCode == 0, $"Get-EmbeddedThemeViews failed: {stderr}");
            }

            var viewsFolder = Path.Combine(published, "Views");
            var overriddenLayout = Path.Combine(viewsFolder, "WebsiteLayout.cshtml");
            var customLayout = Path.Combine(viewsFolder, "CustomThemeLayout.cshtml");
            var signInLayout = Path.Combine(viewsFolder, "WebsiteSignIn.cshtml");
            Assert.True(File.Exists(overriddenLayout));
            Assert.True(File.Exists(customLayout));
            Assert.True(File.Exists(signInLayout));
            Assert.Contains("Custom downstream WebsiteLayout override", File.ReadAllText(overriddenLayout));
            Assert.Contains("Custom downstream layout", File.ReadAllText(customLayout));

            // Boot-time EnsureTemplates must recognize the extracted views as already matching the winning libraries (zero rewrites).
            var sentinel = new DateTime(2021, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var file in Directory.GetFiles(viewsFolder)) File.SetLastWriteTimeUtc(file, sentinel);

            var customAssembly = Assembly.Load(File.ReadAllBytes(customDllPath));
            var plugin = new WebsiteThemePlugin();
            var ordered = SharedViews.Ordered(
                [new ThemeLibrary(customAssembly), new ThemeLibrary(plugin.GetType().Assembly)],
                [new AppHostPluginRegistration(plugin)]);
            var logger = new ListLogger();
            SharedViews.EnsureTemplates(new Environment(published), logger, ordered);

            Assert.Empty(logger.Messages);
            Assert.All(Directory.GetFiles(viewsFolder), file => Assert.Equal(sentinel, File.GetLastWriteTimeUtc(file)));
        }
        finally { root.Delete(recursive: true); }
    }

    private static void EmitCustomThemeLibraryAssembly(string outputPath, params (string Name, string Content)[] views)
    {
        const string source = """
            using Umbraco.Cms.Core.Composing;
            using Umbraco.Cms.Core.DependencyInjection;
            using UmbracoAppHost.Themes;

            namespace CustomSiteIdentity;

            public sealed class CustomThemeComposer : IComposer
            {
                public void Compose(IUmbracoBuilder builder)
                {
                    builder.AddSiteTheme(new SiteTheme(
                        "website",
                        "CustomThemeLayout.cshtml",
                        "WebsiteSignIn.cshtml",
                        Assembly: typeof(CustomThemeComposer).Assembly));
                }
            }
            """;

        var manifestBuilder = new StringBuilder();
        manifestBuilder.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><Manifest><ManifestVersion>1.0</ManifestVersion><FileSystem><Directory Name=\"Views\">");
        var resources = new List<ResourceDescription>();
        foreach (var (name, content) in views)
        {
            var resourceName = $"CustomSiteIdentity.Views.{name}";
            manifestBuilder.Append($"<File Name=\"{name}\"><ResourcePath>{resourceName}</ResourcePath></File>");
            var bytes = Encoding.UTF8.GetBytes(content);
            resources.Add(new ResourceDescription(resourceName, () => new MemoryStream(bytes), isPublic: true));
        }
        manifestBuilder.Append("</Directory></FileSystem></Manifest>");
        var manifestBytes = Encoding.UTF8.GetBytes(manifestBuilder.ToString());
        resources.Add(new ResourceDescription("Microsoft.Extensions.FileProviders.Embedded.Manifest.xml", () => new MemoryStream(manifestBytes), isPublic: true));

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .ToArray();

        var compilation = CSharpCompilation.Create(
            "CustomSiteIdentity",
            [CSharpSyntaxTree.ParseText(source)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var emit = compilation.Emit(outputPath, manifestResources: resources);
        Assert.True(emit.Success, string.Join(System.Environment.NewLine, emit.Diagnostics));
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "UmbracoAppHost.slnx"))) return dir.FullName;
        throw new InvalidOperationException("Could not locate UmbracoAppHost.slnx.");
    }

    private sealed class Environment(string root) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Shared views tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
