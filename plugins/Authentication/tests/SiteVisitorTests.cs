using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Authentication.Tests;

[Collection("Authentication host")]
public sealed class SiteVisitorTests(AuthenticationTestSite fixture)
{
    [Fact]
    public async Task Concurrent_page_visitors_wait_for_the_same_authenticated_session()
    {
        using var scope = fixture.Site.CreateScope();
        var ticket = new TaskCompletionSource<AuthenticateResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddSingleton(ticket);
        const string scheme = Constants.Security.BackOfficeExposedAuthenticationType;
        registrations.AddAuthentication().AddScheme<AuthenticationSchemeOptions, DelayedAuthenticationHandler>(scheme, _ => { });
        using var services = registrations.BuildServiceProvider();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var original = accessor.HttpContext;
        accessor.HttpContext = new DefaultHttpContext { RequestServices = services };
        try
        {
            var visitor = scope.ServiceProvider.GetRequiredService<IPageVisitor>();
            var first = visitor.GetAsync();
            var second = visitor.GetAsync();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);

            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Constants.Security.SuperUserKey.ToString())], scheme);
            ticket.SetResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), scheme)));
            Assert.True((await first).IsBackOfficeUser);
            Assert.True((await second).IsBackOfficeUser);
        }
        finally
        {
            accessor.HttpContext = original;
        }
    }

    private sealed class DelayedAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder, TaskCompletionSource<AuthenticateResult> ticket)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => ticket.Task;
    }
}
