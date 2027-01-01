using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using AurorisNet.AppBlocks.Authentication;
using IdentityServer.Sso;
using UmbracoAppHost.Themes;

namespace UmbracoAppHost.Authentication;

/// <summary>
/// The website member and the independent backoffice session, resolved once per request.
/// </summary>
public sealed class SiteVisitor(IMemberManager memberManager, SsoProviderCatalog providers, IHttpContextAccessor httpContextAccessor,
    ApplicationAccessPolicy access, IOptions<IdentityServerSettings> identityServer, IPreviewService preview) : IPageVisitor
{
    private readonly Lock resolutionLock = new();
    private Task<SiteVisitor>? resolution;

    async Task<PageVisitorState> IPageVisitor.GetAsync()
    {
        await ResolveAsync();
        return new(Name, UserName, Email, IsMember, IsBackOfficeUser)
        {
            SignOutPath = IsMember ? ApplicationAccountController.SignOutPath : null,
        };
    }

    /// <summary>The display name of the signed-in member; null for an anonymous visitor.</summary>
    public string? Name { get; private set; }

    /// <summary>The account's username, as Umbraco knows it; null for an anonymous visitor.</summary>
    public string? UserName { get; private set; }

    /// <summary>The account's email address, when it has one.</summary>
    public string? Email { get; private set; }

    public bool IsSignedIn => IsMember;

    /// <summary>A member signs out on the website; a backoffice user signs out in the backoffice.</summary>
    public bool IsMember { get; private set; }

    public bool IsBackOfficeUser { get; private set; }

    /// <summary>The sign-in providers to offer members, one button each.</summary>
    public IReadOnlyList<SsoProvider> Providers { get; } = providers.MemberLogins.ToList();

    /// <summary>The configured identity server starts member sign-in; other providers remain explicit choices.</summary>
    public SsoProvider? AutomaticProvider => identityServer.Value is { Enabled: true, MemberEnabled: true } settings
        ? Providers.FirstOrDefault(provider => provider.MemberScheme == settings.MemberScheme)
        : null;

    /// <summary>Only a fresh visit to a sign-in view starts SSO, never a callback or a submitted form.</summary>
    public bool ShouldStartMemberSignIn(bool hasErrors, bool requiresTwoFactor)
    {
        var request = httpContextAccessor.HttpContext?.Request;
        return !IsMember && !preview.IsInPreview() && AutomaticProvider is not null && request is not null
            && !request.Cookies.ContainsKey(MemberSignOut.Cookie) && !SignInWasLost && HttpMethods.IsGet(request.Method) && !hasErrors && !requiresTwoFactor
            && !request.Query.ContainsKey("ufprt")
            && !request.Query.ContainsKey(SsoLoginUrls.LocalParameter)
            && !request.Query.ContainsKey(SsoRefusal.DeniedParameter);
    }

    private const string AttemptsCookie = "AppHost.MemberSignInAttempts";

    /// <summary>
    /// Automatic sign-in ran twice within a minute and this browser is still anonymous, so a third try would end the same way. A browser
    /// that holds the site's cookies from https does this on http, where it refuses to replace them.
    /// </summary>
    public bool SignInWasLost => !IsMember && httpContextAccessor.HttpContext?.Request.Cookies[AttemptsCookie] == "2";

    /// <summary>Call before redirecting to <see cref="AutomaticProvider"/>.</summary>
    public void CountAutomaticSignIn()
    {
        if (httpContextAccessor.HttpContext is not { } context) return;
        // Not marked secure, so that http can write it where https wrote it before.
        context.Response.Cookies.Append(AttemptsCookie, context.Request.Cookies.ContainsKey(AttemptsCookie) ? "2" : "1", AttemptsOptions(context.Request));
    }

    private static CookieOptions AttemptsOptions(HttpRequest request) => new()
    {
        HttpOnly = true, IsEssential = true, SameSite = SameSiteMode.Lax, MaxAge = TimeSpan.FromMinutes(1),
        Path = request.PathBase.HasValue ? request.PathBase.ToUriComponent() : "/",
    };

    /// <summary>The reason a provider put on the query string after refusing a sign-in, if any.</summary>
    public string? Denied =>
        httpContextAccessor.HttpContext?.Request.Query[SsoRefusal.DeniedParameter].ToString() is { Length: > 0 } reason ? reason : null;

    /// <summary>The refusal's code, for a text in the visitor's language. Single sign-on 1.1.0 and earlier send none.</summary>
    public string? DeniedCode =>
        httpContextAccessor.HttpContext?.Request.Query["sso-denied-code"].ToString() is { Length: > 0 } code ? code : null;

    /// <summary>Shares the identity lookup across callers in the current request.</summary>
    public Task<SiteVisitor> ResolveAsync()
    {
        lock (resolutionLock) return resolution ??= ResolveCurrentVisitorAsync();
    }

    private async Task<SiteVisitor> ResolveCurrentVisitorAsync()
    {
        var context = httpContextAccessor.HttpContext;
        if (context is null)
            return this;

        IsBackOfficeUser = await access.BackOfficeUserAsync(context) is not null;
        if (memberManager.IsLoggedIn())
        {
            var member = await memberManager.GetCurrentMemberAsync();
            if (member is not null)
            {
                Name = string.IsNullOrWhiteSpace(member.Name) ? member.UserName : member.Name;
                UserName = member.UserName;
                Email = member.Email;
                IsMember = true;
                if (context.Request.Cookies.ContainsKey(MemberSignOut.Cookie) && !context.Response.HasStarted)
                    context.Response.Cookies.Delete(MemberSignOut.Cookie, MemberSignOut.Options(context.Request));
                if (context.Request.Cookies.ContainsKey(AttemptsCookie) && !context.Response.HasStarted)
                    context.Response.Cookies.Delete(AttemptsCookie, AttemptsOptions(context.Request));
            }
        }
        return this;
    }
}
