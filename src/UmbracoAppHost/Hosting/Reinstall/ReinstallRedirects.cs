using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Persistence.Repositories;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// Carries the addresses Umbraco remembers for pages that were renamed or moved. uSync does not export them. An address below a
/// domain begins with the id of the page the domain is set on, and a reinstall gives that page another id.
/// </summary>
internal static class ReinstallRedirects
{
    internal static readonly (string Name, string Sql)[] Queries = [
        ("Redirects", "SELECT id,contentKey,createDateUtc,url,culture FROM umbracoRedirectUrl"),
        ("DomainRoots", """
            SELECT DISTINCT d.domainRootStructureID AS id,n.uniqueId AS [key] FROM umbracoDomain d
            JOIN umbracoNode n ON n.id=d.domainRootStructureID
            """),
    ];

    /// <summary>Replaces what the import itself recorded, such as the address a draft had for a moment, with the saved addresses.</summary>
    internal static void Restore(IServiceProvider services, ReinstallAccounts.Archive data, ILogger logger)
    {
        // An archive from an earlier release holds no addresses, and the import's own are then all there is.
        if (!data.Tables.ContainsKey("Redirects")) return;
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        var entities = provider.GetRequiredService<IEntityService>();
        var redirects = provider.GetRequiredService<IRedirectUrlRepository>();
        var pages = new Dictionary<Guid, int?>();
        int? Page(Guid key) => pages.TryGetValue(key, out var id) ? id
            : pages[key] = entities.GetId(key, UmbracoObjectTypes.Document) is { Success: true } found ? found.Result : null;
        var roots = data["DomainRoots"].ToDictionary(row => row.Number("id"), row => row.Key());
        var (restored, dropped) = (0, 0);

        using var unit = provider.GetRequiredService<ICoreScopeProvider>().CreateCoreScope();
        redirects.DeleteAll();
        foreach (var row in data["Redirects"])
        {
            var url = row.Text("url");
            var path = url.IndexOf('/');
            if (path > 0 && int.TryParse(url.AsSpan(0, path), out var former))
                url = roots.TryGetValue(former, out var root) && Page(root) is { } current ? current + url[path..] : null;
            if (url is null || Page(row.Key("contentKey")) is null) { dropped++; continue; }
            redirects.Save(new RedirectUrl {
                Key = row.Key("id"), ContentKey = row.Key("contentKey"), Url = url, Culture = row["culture"],
                CreateDateUtc = DateTime.SpecifyKind(row.Date("createDateUtc")!.Value, DateTimeKind.Utc),
            });
            restored++;
        }
        unit.Complete();
        if (restored + dropped > 0)
            logger.LogInformation("Restored {Count} saved redirects. {Dropped} led to a page or a domain the site no longer has.", restored, dropped);
    }
}
