using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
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

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}", "success", "Discovery metadata reachable at ")]
    [InlineData("HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", "warning", "Discovery endpoint returned HTTP 500 from ")]
    // The server takes the connection and closes it without an answer.
    [InlineData("", "warning", "Could not reach ")]
    public async Task The_identity_servers_answer_to_a_discovery_request_is_reported_as_it_came(string answer, string severity, string detail)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = $"http://{listener.LocalEndpoint}";
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var requests = new ConcurrentQueue<string>();
        // A client may ask again on a new connection when the first closes on it, so every connection is answered alike.
        var serving = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var connection = await listener.AcceptTcpClientAsync(stop.Token);
                    try
                    {
                        await using var stream = connection.GetStream();
                        var request = new StringBuilder();
                        var buffer = new byte[1024];
                        while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                        {
                            var read = await stream.ReadAsync(buffer, stop.Token);
                            if (read == 0) break;
                            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }
                        requests.Enqueue(request.ToString());
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), stop.Token);
                    }
                    catch (IOException)
                    {
                        // The client gave this connection up.
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellation);
        var check = new AuthenticationPostureCheck(
            new StaticOptionsMonitor<BreakGlassSettings>(new BreakGlassSettings()),
            Options.Create(new HostingSettings()),
            // The authority as a site would write it, with a slash at its end.
            Options.Create(new IdentityServerSettings { Enabled = true, Authority = address + "/" }));
        var report = new AppHostPostureReport(includeNetworkProbes: true);
        await check.CheckAsync(report, cancellation);

        await stop.CancelAsync();
        await serving;

        Assert.NotEmpty(requests);
        Assert.All(requests, request => Assert.StartsWith("GET /.well-known/openid-configuration HTTP/1.1\r\n", request));
        var probe = Assert.Single(report.Probes);
        Assert.Equal("IdentityServer", probe.Label);
        Assert.Equal(severity, probe.Severity);
        Assert.StartsWith(detail + address, probe.Detail);
        Assert.Empty(report.Alerts);
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
