using DirectoryAccounts;
using IdentityServer.Sso;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models.Membership;

namespace UmbracoAppHost.Authentication;

/// <summary>
/// AppHost's account retirement, for the Add from directory dialog: an account renamed to its SID
/// or to the retired- prefix is retired. See "Retiring accounts" in docs/sign-in-and-accounts.md.
/// </summary>
internal sealed class AppHostRetiredAccountPolicy(IOptions<AccountsSettings> accounts) : IRetiredAccountPolicy
{
    public bool IsRetired(IMembershipUser account) => AccountRetirement.IsRetired(account.Username);

    public string RestoreAdvice(DirectoryAccountKind kind)
    {
        var (noun, section) = kind == DirectoryAccountKind.User ? ("user", "Users") : ("member", "Members");
        return $"For a returning person with a retained Windows link, review the original {noun}'s groups in {section}, "
            + "restore its username and email, then enable it. Renaming the account does not remove the link. "
            + (accounts.Value.LinkByUserNameOnFirstSignIn
                ? "For an older account without a link, verify the person's identity before restoring it for first sign-in."
                : "An older account without a link requires separate directory provisioning. See Retiring accounts in the sign-in guide.");
    }
}

/// <summary>
/// AppHost's single sign-on, for the Add from directory dialog: links from the removed Windows
/// provider still count, and Accounts:LinkByUserNameOnFirstSignIn decides whether a first
/// sign-in claims an account by its name.
/// </summary>
internal sealed class AppHostSignInLinkPolicy(IOptions<AccountsSettings> accounts) : ISignInLinkPolicy
{
    public IEnumerable<string> PreviousLoginProviders(DirectoryAccountKind kind)
        => [kind == DirectoryAccountKind.User ? LegacyWindowsLoginSchemes.BackOffice : LegacyWindowsLoginSchemes.Member];

    public bool FirstSignInLinksByName => accounts.Value.LinkByUserNameOnFirstSignIn;
}
