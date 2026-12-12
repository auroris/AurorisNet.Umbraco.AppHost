using IdentityServer.Sso;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;

namespace UmbracoAppHost.Authentication;

/// <summary>Creates or reuses the website member for a newly provisioned backoffice user.</summary>
internal sealed class BackOfficeMemberProvisioning(IMemberService members, IMemberManager manager,
    ICoreScopeProvider scopes, IOptions<AccountsSettings> accounts, IConfiguration configuration) : IUserValidator<BackOfficeIdentityUser>, DirectoryAccounts.IBackOfficeMemberProvisioner
{
    // Return the conflict through Identity's normal validation response in the backoffice and SSO.
    public Task<IdentityResult> ValidateAsync(UserManager<BackOfficeIdentityUser> userManager, BackOfficeIdentityUser user)
    {
        if (user.HasIdentity || user.Kind == UserKind.Api || user.UserName is null || user.Email is null)
            return Task.FromResult(IdentityResult.Success);
        return Task.FromResult(Match(user.UserName, user.Email, out _));
    }

    private string[] ConfiguredRoles() => (configuration.GetSection("Accounts:BackOfficeMemberGroups").Get<string[]>() ?? [])
        .Where(group => !string.IsNullOrWhiteSpace(group)).Select(group => group.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private IdentityResult Match(string username, string email, out IMember? member)
    {
        var matches = members.GetMembersByEmail(email).Append(members.GetByUsername(username)).OfType<IMember>()
            .DistinctBy(candidate => candidate.Key).Take(2).ToArray();
        member = matches.FirstOrDefault();
        if (matches.Length > 1)
            return IdentityResult.Failed(new IdentityError
            {
                Code = "ConflictingMembers",
                Description = $"Backoffice username '{username}' and email '{email}' match different members. Resolve the conflict in Members and retry.",
            });
        if (member is not null && (!member.IsApproved || member.IsLockedOut || AccountRetirement.IsRetired(member.Username)))
            return IdentityResult.Failed(new IdentityError
            {
                Code = "InactiveMember",
                Description = $"Matched member '{member.Username}' is disabled, locked out, or retired and cannot be reused for backoffice user '{username}'.",
            });

        return IdentityResult.Success;
    }

    // The repository and directory service can use different DI scopes within one Umbraco
    // transaction. Share the exact outcome only for that transaction and account.
    public Task<Guid> EnsureAsync(string username, string email, string? name)
    {
        if (scopes.Context is not { } transaction) return ProvisionAsync(username, email, name);
        var key = $"AppHost.BackOfficeMember:{username.Length}:{username}:{email}";
        return transaction.Enlist(key, () => ProvisionAsync(username, email, name), null)!;
    }

    private async Task<Guid> ProvisionAsync(string username, string email, string? name)
    {
        using var scope = scopes.CreateCoreScope();
        scope.WriteLock(Constants.Locks.MemberTree);
        var match = Match(username, email, out var member);
        if (!match.Succeeded) throw new InvalidOperationException(string.Join(" ", match.Errors.Select(error => error.Description)));
        if (member is null)
        {
            member = members.CreateMemberWithIdentity(username, email, string.IsNullOrWhiteSpace(name) ? username : name,
                accounts.Value.MemberTypeAlias, isApproved: true);
            if (!member.HasIdentity)
                throw new InvalidOperationException($"Creation of member '{username}' was cancelled.");
            await ProvisionedMemberPassword.InitializeAsync(member, manager);
        }

        var roles = ConfiguredRoles();
        if (roles.Length > 0)
        {
            members.AssignRoles([member.Id], roles);
            var missing = roles.Except(members.GetAllRoles(member.Id), StringComparer.OrdinalIgnoreCase).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException($"Could not grant member '{member.Username}' the groups {string.Join(", ", missing)}.");
        }
        scope.Complete();
        return member.Key;
    }
}
