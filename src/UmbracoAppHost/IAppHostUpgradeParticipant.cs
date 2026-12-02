using Microsoft.Extensions.DependencyInjection.Extensions;

namespace UmbracoAppHost;

/// <summary>Application work performed under the instance lease during upgrade by reinstall.</summary>
public interface IAppHostUpgradeParticipant
{
    /// <summary>Export application-specific state before the CMS database is changed.</summary>
    Task ExportAsync(string journalDirectory, CancellationToken cancellationToken) => Task.CompletedTask;
    /// <summary>Convert legacy references in the application's own database, recording completion in its transaction.</summary>
    Task ConvertMemberKeysAsync(IReadOnlyDictionary<int, Guid> memberKeys, CancellationToken cancellationToken) => Task.CompletedTask;
    /// <summary>Finish application restoration after accounts, access rules and content are available.</summary>
    Task RestoreAsync(string journalDirectory, CancellationToken cancellationToken) => Task.CompletedTask;
}

public static class AppHostUpgradeParticipantExtensions
{
    public static IServiceCollection AddAppHostUpgradeParticipant<T>(this IServiceCollection services)
        where T : class, IAppHostUpgradeParticipant
    {
        services.TryAddEnumerable(ServiceDescriptor.Scoped<IAppHostUpgradeParticipant, T>());
        return services;
    }
}
