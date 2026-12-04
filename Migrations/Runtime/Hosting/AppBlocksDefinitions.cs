using AurorisNet.AppBlocks.Setup;
using Umbraco.Cms.Core.Events;
using uSync.BackOffice;

namespace UmbracoAppHost.Hosting;

public sealed record SiteOwnedDefinition(Guid Key, string Path);

/// <summary>Which definitions belong to AppBlocks and its companions rather than to this library's saved export.</summary>
public sealed class AppBlocksDefinitions(IEnumerable<PackageDefinitions> schemas, IEnumerable<SiteOwnedDefinition> siteOwned)
{
    /// <summary>
    /// The definitions the saved export deliberately keeps although a schema ships the same key. Each one adds something
    /// only the host can say, and carries everything the schema's has, which the ownership tests check. Everything else
    /// a schema ships is AppBlocks' alone and must not be in the export.
    /// </summary>
    public IReadOnlyDictionary<Guid, string> SiteOwned { get; } = siteOwned.ToDictionary(item => item.Key, item => item.Path);

    internal IReadOnlyList<PackageDefinitions> Packages { get; } = schemas.DistinctBy(schema => schema.Assembly).ToArray();

    private readonly Lazy<HashSet<Guid>> keys = new(() => [.. schemas.DistinctBy(schema => schema.Assembly)
        .SelectMany(schema => schema.Definitions("ContentTypes").Concat(schema.Definitions("DataTypes")))
        .Select(PackageDefinitions.Key)]);

    /// <summary>Whether a uSync item with this key is a definition that only a schema may install or change.</summary>
    public bool Owns(Guid key) => keys.Value.Contains(key) && !SiteOwned.ContainsKey(key);
}

/// <summary>
/// Ensures registered AppBlocks definitions exist before uSync imports content that uses them. During the import,
/// a stale definition in the working folder is skipped so that it cannot overwrite the registered definition.
/// </summary>
public sealed class AppBlocksDefinitionImport(SchemaInstaller installer, AppBlocksDefinitions definitions, ILogger<AppBlocksDefinitionImport> logger)
    : INotificationAsyncHandler<uSyncImportStartingNotification>, INotificationAsyncHandler<uSyncImportingItemNotification>
{
    /// <summary>What an import reports for a file it skipped because AppBlocks installs the definition.</summary>
    public const string Skipped = "AppBlocks installs this definition, so uSync does not import it.";

    /// <summary>
    /// A failure stops the import, because content imported over missing types is lost. uSync logs it as a failed first
    /// boot and records that first boot as done, as it does any failure, so a new site that fails here needs a reset.
    /// </summary>
    public Task HandleAsync(uSyncImportStartingNotification notification, CancellationToken cancellationToken)
        => installer.EnsureAsync(cancellationToken);

    public Task HandleAsync(uSyncImportingItemNotification notification, CancellationToken cancellationToken)
    {
        if (notification.Item is { } item && Guid.TryParse(item.Attribute("Key")?.Value, out var key) && definitions.Owns(key))
        {
            notification.Cancel = true;
            notification.Message = Skipped;
            logger.LogInformation("Skipped the uSync copy of {Alias} ({Key}), which AppBlocks installs.", item.Attribute("Alias")?.Value, key);
        }
        return Task.CompletedTask;
    }
}
