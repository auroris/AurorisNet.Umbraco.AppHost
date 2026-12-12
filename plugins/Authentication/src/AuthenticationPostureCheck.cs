using BreakGlass;
using IdentityServer.Sso;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Configuration.Models;

namespace UmbracoAppHost.Authentication;

/// <summary>Contributes Authentication-owned operational posture checks (BreakGlass recovery flags and external IdentityServer reachability).</summary>
internal sealed class AuthenticationPostureCheck(
    IOptionsMonitor<BreakGlassSettings> breakGlass,
    IOptions<HostingSettings> hosting,
    IOptions<IdentityServerSettings> identity) : IAppHostPostureCheck
{
    public async Task CheckAsync(AppHostPostureReport report, CancellationToken cancellationToken)
    {
        var recovery = breakGlass.CurrentValue;
        if (!string.IsNullOrWhiteSpace(recovery.AdminPassword))
            report.AddAlert("warning", "breakglass-password", "BreakGlass administrator password is still configured",
                "Remove BreakGlass:AdminPassword (or UmbracoAppHost:AdminPassword) from appsettings/instance settings once signed in, so reloads do not keep resetting the password and clearing 2FA.",
                highlightOnWelcome: true);

        if (recovery.IsDebugSignInActive(hosting.Value.Debug))
            report.AddAlert("error", "breakglass-debug-signin", "BreakGlass debug sign-in is active",
                "BreakGlass:DebugSignIn is enabled while Umbraco:CMS:Hosting:Debug is true. Anyone who knows an enabled backoffice username can sign in with any nonempty password. Disable it immediately after recovery.",
                highlightOnWelcome: true);

        if (!report.IncludeNetworkProbes) return;

        var sso = identity.Value;
        if (!sso.Enabled || string.IsNullOrWhiteSpace(sso.Authority)) return;

        var discoveryUrl = sso.Authority.TrimEnd('/') + "/.well-known/openid-configuration";
        if (!Uri.TryCreate(discoveryUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            report.AddProbeResult("warning", "IdentityServer", "Configured IdentityServer:Authority is not a valid HTTP/HTTPS URL.");
            return;
        }
        try
        {
            using var handler = new HttpClientHandler();
            if (sso.AcceptAnyServerCertificate)
                handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            using var response = await client.GetAsync(uri, cancellationToken);
            if (response.IsSuccessStatusCode)
                report.AddProbeResult("success", "IdentityServer", $"Discovery metadata reachable at {uri.GetLeftPart(UriPartial.Authority)}.");
            else
                report.AddProbeResult("warning", "IdentityServer", $"Discovery endpoint returned HTTP {(int)response.StatusCode} from {uri.GetLeftPart(UriPartial.Authority)}.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            report.AddProbeResult("warning", "IdentityServer", $"Discovery request to {uri.GetLeftPart(UriPartial.Authority)} timed out.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            report.AddProbeResult("warning", "IdentityServer", $"Could not reach {uri.GetLeftPart(UriPartial.Authority)}: {error.Message}");
        }
    }
}
