using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace UmbracoAppHost.Tests;

[Collection("Umbraco hosts")]
public sealed class HttpsRedirectionTests
{
    [Theory]
    [InlineData(null, HttpStatusCode.OK)]
    [InlineData("false", HttpStatusCode.OK)]
    [InlineData("true", HttpStatusCode.TemporaryRedirect)]
    public async Task Only_an_opted_in_site_redirects_HTTP_and_HTTPS_serves_the_asset(
        string? setting, HttpStatusCode expectedStatus)
    {
        const string asset = "/portal/api/reports/ui/ir.js?next=%2Forders";
        var options = new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            VirtualPath = "/portal",
            StartSettings = { ["https_port"] = "8443", ["ForwardedHeaders_Enabled"] = "true" },
        };
        if (setting is not null) options.StartSettings["UmbracoAppHost:RedirectToHttps"] = setting;
        var ct = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(options, ct);
        using var browser = site.CreateClient();
        browser.DefaultRequestHeaders.Host = "portal.example";

        using var http = await browser.GetAsync(asset, ct);
        Assert.Equal(expectedStatus, http.StatusCode);
        if (expectedStatus == HttpStatusCode.TemporaryRedirect)
            Assert.Equal("https://portal.example:8443" + asset, http.Headers.Location?.AbsoluteUri);

        browser.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        using var https = await browser.GetAsync(asset, ct);
        Assert.Equal(HttpStatusCode.OK, https.StatusCode);
        Assert.False(https.Headers.Contains("Strict-Transport-Security"));
    }

    /// <summary>
    /// What a request says about the address it was forwarded for decides the links, redirects and cookies the site
    /// answers with, so it is believed only from a proxy the site lists and only for a host the site lists.
    /// </summary>
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.0.2.1", false)]
    public async Task UmbracoAppHost_ReverseProxy_believes_forwarded_headers_only_from_a_listed_proxy_and_for_a_listed_host(string knownProxy, bool listed)
    {
        const string route = "/__tests/forwarded";
        var ct = TestContext.Current.CancellationToken;
        await using var site = await TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            StartSettings =
            {
                ["UmbracoAppHost:ReverseProxy:KnownProxies:0"] = knownProxy,
                ["UmbracoAppHost:ReverseProxy:AllowedHosts:0"] = "portal.example",
                ["UmbracoAppHost:RedirectToHttps"] = "true",
                ["https_port"] = "8443",
            },
            ConfigureApp = app => app.MapGet(route, (HttpRequest request) => $"{request.Scheme}://{request.Host.Value}"),
        }, ct);
        using var browser = site.CreateClient();
        browser.DefaultRequestHeaders.Host = "internal.example";
        const string unforwarded = "https://internal.example:8443" + route;

        // Reached directly over HTTP, the site sends the visitor to HTTPS at the address the request itself names.
        Assert.Equal(unforwarded, await Seen(null));
        // The site's own test client connects from 127.0.0.1, which is the proxy in the first case and a stranger in the second.
        Assert.Equal(listed ? "https://portal.example" : unforwarded, await Seen("portal.example"));
        // A host the site does not list is never taken for its own, whoever forwards it.
        Assert.DoesNotContain("evil.example", await Seen("evil.example"));

        async Task<string> Seen(string? forwardedHost)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            if (forwardedHost is not null)
            {
                request.Headers.Add("X-Forwarded-For", "203.0.113.9");
                request.Headers.Add("X-Forwarded-Proto", "https");
                request.Headers.Add("X-Forwarded-Host", forwardedHost);
            }
            using var response = await browser.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TemporaryRedirect) return response.Headers.Location!.AbsoluteUri;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync(ct);
        }
    }

    [Fact]
    public async Task UmbracoAppHost_ReverseProxy_refuses_to_start_beside_ASP_NETs_own_forwarded_headers_switch()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => TestSite.StartAsync(new TestSiteOptions
        {
            Application = typeof(Program).Assembly,
            StartSettings =
            {
                ["UmbracoAppHost:ReverseProxy:KnownProxies:0"] = "192.0.2.1",
                ["UmbracoAppHost:ReverseProxy:AllowedHosts:0"] = "portal.example",
                ["ForwardedHeaders_Enabled"] = "true",
            },
        }, TestContext.Current.CancellationToken));
        Assert.Contains("ASPNETCORE_FORWARDEDHEADERS_ENABLED", failure.Message);
    }
}
