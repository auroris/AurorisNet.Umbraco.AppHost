using AurorisNet.AppBlocks.Authentication;
using Umbraco.Cms.Core.Security;

namespace UmbracoAppHost.Themes;

public sealed record PageVisitorState(string? Name, string? UserName, string? Email, bool IsMember, bool IsBackOfficeUser)
{
    public string? SignOutPath { get; init; }
    public bool IsSignedIn => IsMember;
}

public interface IPageVisitor
{
    Task<PageVisitorState> GetAsync();
}

internal sealed class UmbracoPageVisitor(IMemberManager members, ApplicationAccessPolicy access, IHttpContextAccessor http) : IPageVisitor
{
    private readonly Lock _gate = new();
    private Task<PageVisitorState>? _state;

    public Task<PageVisitorState> GetAsync()
    {
        lock (_gate) return _state ??= ReadAsync();
    }

    private async Task<PageVisitorState> ReadAsync()
    {
        if (http.HttpContext is not { } context) return new(null, null, null, false, false);
        var member = members.IsLoggedIn() ? await members.GetCurrentMemberAsync() : null;
        var backOffice = await access.BackOfficeUserAsync(context) is not null;
        return new(string.IsNullOrWhiteSpace(member?.Name) ? member?.UserName : member.Name,
            member?.UserName, member?.Email, member is not null, backOffice);
    }
}
