using Umbraco.Cms.Core.Models.Membership;

namespace UmbracoAppHost;

/// <summary>Resolves the backoffice account linked to the authenticated member's Umbraco identifier.</summary>
public interface IMemberBackOfficeLink
{
    Task<IUser?> FindAsync(string memberId);
}
