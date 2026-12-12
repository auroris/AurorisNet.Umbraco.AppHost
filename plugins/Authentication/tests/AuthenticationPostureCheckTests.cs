using System.Net;
using System.Net.Sockets;
using BreakGlass;
using IdentityServer.Sso;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;
using UmbracoAppHost.Authentication;

namespace UmbracoAppHost.Tests;

public sealed class AuthenticationPostureCheckTests
{
    [Fact]
    public async Task Reports_BreakGlass_password_and_active_debug_sign_in_as_welcome_alerts()
    {
        var check = new AuthenticationPostureCheck(
            new StaticOptionsMonitor<BreakGlassSettings>(new BreakGlassSettings
            {
                AdminPassword = "TempPassword123!",
                DebugSignIn = true,
            }),
            Options.Create(new HostingSettings { Debug = true }),
            Options.Create(new IdentityServerSettings { Enabled = false }));

        var report = new AppHostPostureReport(includeNetworkProbes: false);
        await check.CheckAsync(report, TestContext.Current.CancellationToken);

        var passwordAlert = Assert.Single(report.Alerts, a => a.Code == "breakglass-password");
        Assert.Equal("warning", passwordAlert.Severity);
        Assert.True(passwordAlert.HighlightOnWelcome);

        var debugAlert = Assert.Single(report.Alerts, a => a.Code == "breakglass-debug-signin");
        Assert.Equal("error", debugAlert.Severity);
        Assert.True(debugAlert.HighlightOnWelcome);
    }

    [Fact]
    public async Task Reports_no_alerts_when_BreakGlass_is_clean_and_debug_is_off()
    {
        var check = new AuthenticationPostureCheck(
            new StaticOptionsMonitor<BreakGlassSettings>(new BreakGlassSettings { DebugSignIn = true }),
            Options.Create(new HostingSettings { Debug = false }),
            Options.Create(new IdentityServerSettings { Enabled = true, Authority = "" }));

        var report = new AppHostPostureReport(includeNetworkProbes: true);
        await check.CheckAsync(report, TestContext.Current.CancellationToken);

        Assert.Empty(report.Alerts);
        Assert.Empty(report.Probes);
    }

    [Fact]
    public async Task Reports_invalid_external_authority_only_when_network_probes_are_enabled()
    {
        var check = new AuthenticationPostureCheck(
            new StaticOptionsMonitor<BreakGlassSettings>(new BreakGlassSettings()),
            Options.Create(new HostingSettings()),
            Options.Create(new IdentityServerSettings { Enabled = true, Authority = "not-a-url" }));

        var fast = new AppHostPostureReport(includeNetworkProbes: false);
        await check.CheckAsync(fast, TestContext.Current.CancellationToken);
        Assert.Empty(fast.Probes);

        var full = new AppHostPostureReport(includeNetworkProbes: true);
        await check.CheckAsync(full, TestContext.Current.CancellationToken);
        var probe = Assert.Single(full.Probes);
        Assert.Equal("IdentityServer", probe.Label);
        Assert.Equal("warning", probe.Severity);
    }

    [Fact]
    public async Task A_stalled_discovery_request_warns_but_caller_cancellation_propagates()
    {
        // The socket accepts connections but never sends HTTP headers.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var check = new AuthenticationPostureCheck(
            new StaticOptionsMonitor<BreakGlassSettings>(new BreakGlassSettings()),
            Options.Create(new HostingSettings()),
            Options.Create(new IdentityServerSettings { Enabled = true, Authority = $"http://{listener.LocalEndpoint}" }));
        var report = new AppHostPostureReport(includeNetworkProbes: true);
        await check.CheckAsync(report, TestContext.Current.CancellationToken);
        var warning = Assert.Single(report.Probes);
        Assert.Equal("IdentityServer", warning.Label);
        Assert.Equal("warning", warning.Severity);
        Assert.Contains("timed out", warning.Detail);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.CheckAsync(report, new CancellationToken(true)));
        Assert.Single(report.Probes);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
