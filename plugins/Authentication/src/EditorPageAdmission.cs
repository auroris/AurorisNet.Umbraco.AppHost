using System.Security.Claims;
using AurorisNet.AppBlocks.Authentication;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Actions;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.PublishedContent;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.AuthorizationStatus;

namespace UmbracoAppHost.Authentication;

/// <summary>
/// Authorizes a backoffice report-management request against Umbraco's Update permission on the hosting page,
/// unless the page is protected by a signed-in-member rule or it or a published ancestor has <see cref="MembersOnlyProperty"/> on.
/// </summary>
public sealed class EditorPageAdmission(
    ApplicationAccessPolicy access,
    IUserService users,
    IContentPermissionService permissions,
    IPublicAccessService? publicAccess = null,
    IPublishedContentCache? pages = null,
    IOptions<ProtectedPageAdmissionOptions>? options = null)
    : IProtectedPageAdmission
{
    /// <summary>The Web Page property that keeps backoffice editors out of a branch unless a member it admits.</summary>
    public const string MembersOnlyProperty = "membersOnly";

    public async Task<ClaimsPrincipal?> AdmitAsync(HttpContext context, IPublishedContent page, CancellationToken ct)
    {
        if (IsMemberOnly(page)) return null;
        if (await access.BackOfficeUserAsync(context) is not { } principal) return null;
        ct.ThrowIfCancellationRequested();
        return await CanEditAsync(principal, page) ? principal : null;
    }

    private bool IsMemberOnly(IPublishedContent page)
    {
        if (options?.Value.AdmitsSignedInMembers(publicAccess?.GetEntryForContent(page.Path)) == true) return true;
        // The page and each published ancestor along its path, as the published site has them.
        foreach (var segment in page.Path.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(segment, out var id) && id > 0
                && (id == page.Id ? page : pages?.GetById(false, id)) is { } node && node.GetProperty(MembersOnlyProperty)?.GetValue() is true)
                return true;
        return false;
    }

    /// <summary>
    /// Whether the approved, not locked-out backoffice user the principal names has Umbraco's Update permission on the page.
    /// </summary>
    public async Task<bool> CanEditAsync(ClaimsPrincipal principal, IPublishedContent page)
    {
        var user = await ActiveUserAsync(principal);
        return user is not null
            && await permissions.AuthorizeAccessAsync(user, page.Key, ActionUpdate.ActionLetter) == ContentAuthorizationStatus.Success;
    }

    private async Task<IUser?> ActiveUserAsync(ClaimsPrincipal principal)
    {
        if (ApplicationAccessPolicy.BackOfficeIdentity(principal) is not { } identity) return null;
        var id = identity.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var user = Guid.TryParse(id, out var key) ? await users.GetAsync(key)
            : int.TryParse(id, out var legacyId) ? users.GetUserById(legacyId) : null;
        return user is { IsApproved: true, IsLockedOut: false } ? user : null;
    }
}
