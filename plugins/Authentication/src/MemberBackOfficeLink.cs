using IdentityServer.Sso;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;

namespace UmbracoAppHost.Authentication;

internal sealed class MemberBackOfficeLink(
    IMemberService members,
    IUserService users,
    IExternalLoginWithKeyService logins,
    SsoProviderCatalog providers,
    ILogger<MemberBackOfficeLink> logger) : IMemberBackOfficeLink
{
    public async Task<IUser?> FindAsync(string memberId)
    {
        var member = Guid.TryParse(memberId, out var key) ? members.GetById(key)
            : int.TryParse(memberId, out var id) ? members.GetById(id) : null;
        if (member is not { IsApproved: true, IsLockedOut: false } || AccountRetirement.IsRetired(member.Username)) return null;

        var configured = providers.All.Where(provider => provider.Member && provider.BackOffice).ToArray();
        var schemePairs = configured.Select(provider => (provider.MemberScheme, provider.BackOfficeScheme)).ToList();
        // SSO migrates links from the original Windows provider for both audiences. Only the single
        // configured identity server can inherit those aliases unambiguously.
        if (configured is [var current])
        {
            schemePairs.Add((LegacyWindowsLoginSchemes.Member, current.BackOfficeScheme));
            schemePairs.Add((current.MemberScheme, LegacyWindowsLoginSchemes.BackOffice));
            schemePairs.Add((LegacyWindowsLoginSchemes.Member, LegacyWindowsLoginSchemes.BackOffice));
        }
        var schemes = schemePairs.Distinct().ToLookup(pair => pair.MemberScheme, pair => pair.BackOfficeScheme, StringComparer.Ordinal);
        var matches = from login in logins.GetExternalLogins(member.Key)
                      from scheme in schemes[login.LoginProvider]
                      from link in logins.Find(scheme, login.ProviderKey)
                      where link.LoginProvider == scheme && link.ProviderKey == login.ProviderKey
                      select link;
        IUser? linkedUser = null;
        foreach (var link in matches)
        {
            var user = Guid.TryParse(link.UserId, out var userKey) ? await users.GetAsync(userKey)
                : int.TryParse(link.UserId, out var userId) ? users.GetUserById(userId) : null;
            // A user who may not sign in lends a member nothing, whatever the caller goes on to check.
            if (user is not { IsApproved: true, IsLockedOut: false } || AccountRetirement.IsRetired(user.Username) || user.Kind == UserKind.Api
                || (linkedUser is not null && linkedUser.Key != user.Key))
                return null;
            linkedUser = user;
        }
        if (linkedUser is not null)
            logger.LogDebug("Member {Member} maps to backoffice user {UserName}.", member.Username, linkedUser.Username);
        return linkedUser;
    }
}
