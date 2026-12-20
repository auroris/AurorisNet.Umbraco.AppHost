using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class AppHostStartupTests
{
    [Fact]
    public void Forwarding_requires_trusted_peers_and_exact_hosts()
    {
        var proxy = new ConfigurationBuilder().AddInMemoryCollection().Build().GetSection("UmbracoAppHost:ReverseProxy");
        proxy["AllowedHosts:0"] = "portal.example.org";
        Assert.Throws<InvalidOperationException>(() => UmbracoAppHostExtensions.ProxyHeaders(proxy));
        proxy["KnownNetworks:0"] = "192.0.2.0/24";
        var options = UmbracoAppHostExtensions.ProxyHeaders(proxy);
        Assert.Equal(1, options.ForwardLimit);
        Assert.Empty(options.KnownProxies);
        Assert.Equal(IPNetwork.Parse("192.0.2.0/24"), Assert.Single(options.KnownIPNetworks));
        Assert.Equal("portal.example.org", Assert.Single(options.AllowedHosts));
        proxy["AllowedHosts:0"] = "*";
        Assert.Throws<InvalidOperationException>(() => UmbracoAppHostExtensions.ProxyHeaders(proxy));
    }

    [Theory]
    [InlineData("ForwardLimit", "0")]
    [InlineData("ForwardLimit", "-1")]
    [InlineData("AllowedHosts:0", null)]
    [InlineData("AllowedHosts:0", "bad host")]
    [InlineData("AllowedHosts:0", "*.example.org")]
    [InlineData("AllowedHosts:1", "*")]
    [InlineData("KnownProxies:0", null)]
    public void Forwarding_refuses_a_setting_that_would_believe_any_proxy_host_or_number_of_hops(string key, string? value)
    {
        var settings = TrustedProxy();
        Assert.Equal(1, UmbracoAppHostExtensions.ProxyHeaders(Section(settings)).ForwardLimit);
        if (value is null) settings.Remove(key);
        else settings[key] = value;
        var refusal = Assert.Throws<InvalidOperationException>(() => UmbracoAppHostExtensions.ProxyHeaders(Section(settings)));
        Assert.Contains("UmbracoAppHost:ReverseProxy", refusal.Message);
    }

    /// <summary>
    /// ASP.NET trusts the loopback addresses until they are cleared, which would let anything on the server itself name
    /// the visitor's address, scheme and host.
    /// </summary>
    [Fact]
    public void Forwarding_believes_only_the_configured_proxies_networks_and_hosts()
    {
        var settings = TrustedProxy();
        settings["KnownProxies:1"] = "2001:db8::10";
        settings["KnownNetworks:0"] = "198.51.100.0/24";
        settings["AllowedHosts:1"] = "www.example.org";
        settings["ForwardLimit"] = "2";
        var options = UmbracoAppHostExtensions.ProxyHeaders(Section(settings));
        const Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders all = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
            | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost;
        Assert.Equal(all, options.ForwardedHeaders);
        Assert.Equal(2, options.ForwardLimit);
        Assert.Equal(new[] { IPAddress.Parse("192.0.2.10"), IPAddress.Parse("2001:db8::10") }, options.KnownProxies);
        Assert.Equal(IPNetwork.Parse("198.51.100.0/24"), Assert.Single(options.KnownIPNetworks));
        Assert.Equal(new[] { "portal.example.org", "www.example.org" }, options.AllowedHosts);
    }

    /// <summary>A mistyped entry stops the start with the setting and the value, so the administrator knows which line to fix.</summary>
    [Theory]
    [InlineData("KnownProxies:1", "192.0.2.300", "UmbracoAppHost:ReverseProxy:KnownProxies")]
    [InlineData("KnownProxies:1", "proxy.example.org", "UmbracoAppHost:ReverseProxy:KnownProxies")]
    [InlineData("KnownProxies:1", "192.0.2.0/24", "UmbracoAppHost:ReverseProxy:KnownProxies")]
    [InlineData("KnownProxies:1", "", "UmbracoAppHost:ReverseProxy:KnownProxies")]
    [InlineData("KnownNetworks:0", "198.51.100.0", "UmbracoAppHost:ReverseProxy:KnownNetworks")]
    [InlineData("KnownNetworks:0", "198.51.100.0/33", "UmbracoAppHost:ReverseProxy:KnownNetworks")]
    [InlineData("KnownNetworks:0", "198.51.100.0/", "UmbracoAppHost:ReverseProxy:KnownNetworks")]
    [InlineData("KnownNetworks:0", "office", "UmbracoAppHost:ReverseProxy:KnownNetworks")]
    public void Forwarding_names_the_setting_and_the_value_of_a_proxy_or_network_it_cannot_read(string key, string value, string setting)
    {
        var settings = TrustedProxy();
        settings[key] = value;
        var refusal = Assert.Throws<InvalidOperationException>(() => UmbracoAppHostExtensions.ProxyHeaders(Section(settings)));
        Assert.Contains(setting, refusal.Message);
        Assert.Contains($"'{value}'", refusal.Message);
    }

    private static Dictionary<string, string?> TrustedProxy() => new()
    {
        ["KnownProxies:0"] = "192.0.2.10",
        ["AllowedHosts:0"] = "portal.example.org",
    };

    private static IConfigurationSection Section(Dictionary<string, string?> settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings.Select(setting =>
            KeyValuePair.Create("UmbracoAppHost:ReverseProxy:" + setting.Key, setting.Value))).Build().GetSection("UmbracoAppHost:ReverseProxy");

    [Theory]
    [InlineData("lock", "instance lock")]
    [InlineData("update", "update-site.ps1")]
    [InlineData("settings", "Check instance.json")]
    [InlineData("application-settings", "appsettings JSON")]
    [InlineData("media", "the media folder")]
    [InlineData("views", "Views folder")]
    [InlineData("runtime", "Umbraco:CMS:Global:UseHttps")]
    [InlineData("cms-database", "Umbraco could not open its CMS database")]
    [InlineData("host-check", "Configure the case database")]
    [InlineData("exception", "host log")]
    public async Task Failure_serves_a_standalone_page_before_installation(string fault, string remedy)
    {
        var root = Directory.CreateTempSubdirectory("apphost-diagnostic-").FullName;
        var instance = Path.Combine(root, "instance");
        var state = Directory.CreateDirectory(Path.Combine(instance, ".apphost")).FullName;
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        try
        {
            using var held = fault == "lock" ? File.Open(Path.Combine(state, "run.lock"), FileMode.CreateNew, FileAccess.Write, FileShare.None) : null;
            if (fault == "update") Directory.CreateDirectory(Path.Combine(state, "pending-update"));
            if (fault == "settings") File.WriteAllText(Path.Combine(instance, "instance.json"), "{");
            if (fault == "application-settings") File.WriteAllText(Path.Combine(root, "appsettings.json"), "{");
            if (fault == "media") File.WriteAllText(Path.Combine(instance, "media"), "in the way");
            if (fault == "views") File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(instance, "data", "templates")).FullName, "Views"), "in the way");
            if (fault == "cms-database") File.WriteAllText(Path.Combine(root, "broken.db"), "invalid SQLite database");

            using var port = new TcpListener(IPAddress.Loopback, 0);
            port.Start();
            var address = $"http://127.0.0.1:{((IPEndPoint)port.LocalEndpoint).Port}";
            port.Stop();
            var run = AppHostStartup.RunAsync<CaseSite>(["--contentRoot", root, "--InstanceRoot", instance, "--urls", address,
                "--applicationName", typeof(Program).Assembly.GetName().Name!, "--fault", fault,
                "--" + TestSite.RunnerAssemblyExclusionSetting, "xunit.",
                .. (fault == "runtime" ? new[] { "--Umbraco:CMS:Runtime:Mode", "Production" } : Array.Empty<string>()),
                .. (fault == "cms-database" ? new[] { "--ConnectionStrings:umbracoDbDSN", $"Data Source={Path.Combine(root, "broken.db")}",
                    "--ConnectionStrings:umbracoDbDSN_ProviderName", "Microsoft.Data.Sqlite" } : Array.Empty<string>())], stopped.Token);
            try
            {
                using var client = new HttpClient { BaseAddress = new Uri(address) };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                foreach (var path in new[] { "/", "/portal/umbraco/" })
                {
                    using var response = await GetWhenListening(client, path, run, timeout.Token);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                    Assert.True(response.Headers.CacheControl?.NoStore);
                    var page = await response.Content.ReadAsStringAsync(timeout.Token);
                    Assert.Contains(remedy, page);
                    Assert.Contains("Reference:", page);
                    Assert.DoesNotContain(root, page);
                    Assert.DoesNotContain("private-diagnostic-detail", page);
                    if (fault != "cms-database") Assert.DoesNotContain("Umbraco could not open its CMS database", page);
                    if (fault is "host-check" or "media")
                    {
                        Assert.Contains("&lt;dbo&gt;", page);
                        Assert.Contains("Set the second database", page);
                    }
                }
                Assert.False(File.Exists(Path.Combine(instance, "data", "Umbraco.sqlite.db")));
                if (fault == "host-check")
                {
                    Assert.True(File.Exists(Path.Combine(root, "check-ran")));
                    var localReport = Path.Combine(state, "last-startup-failure.txt");
                    Assert.True(File.Exists(localReport));
                    Assert.Contains(root, File.ReadAllText(localReport));
                    using var released = File.Open(Path.Combine(state, "run.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
            }
            finally
            {
                await stopped.CancelAsync();
                await run;
            }
        }
        finally
        {
            await Serilog.Log.CloseAndFlushAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<HttpResponseMessage> GetWhenListening(HttpClient client, string path, Task run, CancellationToken token)
    {
        while (true)
        {
            if (run.IsCompleted) await run;
            try { return await client.GetAsync(path, token); }
            catch (HttpRequestException) { await Task.Delay(100, token); }
        }
    }

    private abstract class CaseSite : IUmbracoAppHost
    {
        public static void ConfigureServices(WebApplicationBuilder builder)
        {
            builder.Services.AddAppHostStartupCheck<CaseDatabaseCheck>();
            builder.Services.AddHostedService<MustNotStart>();
        }
    }

    private sealed class CaseDatabaseCheck(IConfiguration configuration, IHostEnvironment environment) : IAppHostStartupCheck
    {
        public async Task CheckAsync(AppHostStartupReport report, CancellationToken cancellationToken)
        {
            if (configuration["fault"] == "exception") throw new InvalidOperationException("private-diagnostic-detail");
            await File.WriteAllTextAsync(Path.Combine(environment.ContentRootPath, "check-ran"), "", cancellationToken);
            report.AddProblem("The case database uses the wrong schema.", "Configure the case database to use <dbo>.");
            report.AddProblem("A second database is missing.", "Set the second database in instance.json.");
        }
    }

    private sealed class MustNotStart : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("Site hosted services started.");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
