using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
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
        var packaged = ThemeLibrary.For(plugin.GetType());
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
            var logger = new ListLogger();

            SharedViews.EnsureTemplates(site, logger, [first, second]);
            Assert.Equal("second", File.ReadAllText(Path.Combine(views, "Shared.cshtml")));
            Assert.Equal("only first", File.ReadAllText(Path.Combine(views, "OnlyFirst.cshtml")));
            Assert.Equal("@using Host", File.ReadAllText(Path.Combine(views, "_ViewImports.cshtml")));
            Assert.Equal("own", File.ReadAllText(Path.Combine(views, "Own.cshtml")));
            // Nothing says that somebody edited the stale copy, so its replacement is no news.
            Assert.Empty(logger.Messages);

            var written = Directory.GetFiles(views).ToDictionary(path => path, File.GetLastWriteTimeUtc);
            foreach (var path in written.Keys) File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            SharedViews.EnsureTemplates(site, logger, [first, second]);
            Assert.Empty(logger.Messages);
            Assert.All(Directory.GetFiles(views), path => Assert.Equal(new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(path)));
            Assert.Equal(written.Keys.Order(), Directory.GetFiles(views).Order());

            // An edit stays over restarts, until the library ships another version of that view.
            File.WriteAllText(Path.Combine(views, "Shared.cshtml"), "edited");
            SharedViews.EnsureTemplates(site, logger, [first, second]);
            Assert.Equal("edited", File.ReadAllText(Path.Combine(views, "Shared.cshtml")));
            File.WriteAllText(Path.Combine(root.FullName, "first", "Views", "OnlyFirst.cshtml"), "only first, next version");
            File.WriteAllText(Path.Combine(root.FullName, "second", "Views", "Shared.cshtml"), "second, next version");
            SharedViews.EnsureTemplates(site, logger, [first, second]);
            Assert.Equal("only first, next version", File.ReadAllText(Path.Combine(views, "OnlyFirst.cshtml")));
            Assert.Equal("second, next version", File.ReadAllText(Path.Combine(views, "Shared.cshtml")));
            var message = Assert.Single(logger.Messages);
            Assert.Contains("Views/Shared.cshtml", message);
            Assert.DoesNotContain("OnlyFirst", message);

            // The site's own version of a name wins over every library's.
            using var host = Library(Path.Combine(root.FullName, "host"), ("Shared.cshtml", "the site's"));
            SharedViews.EnsureTemplates(site, logger, [first, second], host);
            Assert.Equal("the site's", File.ReadAllText(Path.Combine(views, "Shared.cshtml")));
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
            builder.Configuration["InstanceRoot"] = Path.Combine(root.FullName, "instance");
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
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "Views")));
            var templatesRoot = provider.GetRequiredService<InstanceViews>().Root;
            var importsPath = Path.Combine(templatesRoot, "Views", "_ViewImports.cshtml");
            var layoutPath = Path.Combine(templatesRoot, "Views", "WebsiteLayout.cshtml");
            var markerPath = Path.Combine(root.FullName, "uSync", "usync.config");
            Assert.True(File.Exists(importsPath));
            Assert.True(File.Exists(layoutPath));
            Assert.True(File.Exists(markerPath));

            var native = provider.GetRequiredService<Umbraco.Cms.Core.IO.FileSystems>();
            using var template = new MemoryStream(Encoding.UTF8.GetBytes("@* Native template *@"));
            native.MvcViewsFileSystem.AddFile("NativeTemplate.cshtml", template, true);
            Assert.True(File.Exists(Path.Combine(templatesRoot, "Views", "NativeTemplate.cshtml")));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "Views")));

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

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
