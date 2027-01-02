using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Extensions;
using uSync.BackOffice.Services;

namespace UmbracoAppHost.Hosting;

/// <summary>
/// Keeps the approved version of a published page or Library item that has unpublished changes. A uSync file holds one
/// value for each property, the last saved one, and says whether the item is published, so importing it publishes the
/// draft. The archive carries both versions out of the original database. After the import each such item is published
/// again as it was approved, and the imported draft is then saved over it as unpublished changes. A page the import could not
/// publish is published here, or once the applications have started and installed what it needs.
/// </summary>
internal static class ReinstallDrafts
{
    private const string Edited = """
        SELECT d.nodeId,v.id AS versionId,v.text,v.[current],dv.published,dv.templateId FROM umbracoDocument d
        JOIN umbracoContentVersion v ON v.nodeId=d.nodeId JOIN umbracoDocumentVersion dv ON dv.id=v.id
        WHERE d.published=1 AND d.edited=1 AND (v.[current]=1 OR dv.published=1)
        UNION ALL
        SELECT e.nodeId,v.id,v.text,v.[current],ev.published,NULL FROM umbracoElement e
        JOIN umbracoContentVersion v ON v.nodeId=e.nodeId JOIN umbracoElementVersion ev ON ev.id=v.id
        WHERE e.published=1 AND e.edited=1 AND (v.[current]=1 OR ev.published=1)
        """;

    /// <summary>The current and the published version of each item that has both, as <see cref="ReinstallAccounts.CaptureAsync"/> reads them.</summary>
    internal static readonly (string Name, string Sql)[] Queries = [
        ("DraftVersions", $"""
            SELECT n.uniqueId AS [key],x.text AS name,x.[current],x.published,t.uniqueId AS templateKey FROM ({Edited}) x
            JOIN umbracoNode n ON n.id=x.nodeId LEFT JOIN umbracoNode t ON t.id=x.templateId WHERE n.trashed=0
            """),
        ("DraftCultures", $"""
            SELECT n.uniqueId AS [key],x.[current],x.published,l.languageISOCode,c.name FROM ({Edited}) x
            JOIN umbracoNode n ON n.id=x.nodeId JOIN umbracoContentVersionCultureVariation c ON c.versionId=x.versionId
            JOIN umbracoLanguage l ON l.id=c.languageId WHERE n.trashed=0
            """),
        ("DraftProperties", $"""
            SELECT n.uniqueId AS [key],x.[current],x.published,t.Alias,l.languageISOCode,p.segment,
                   p.intValue,p.decimalValue,p.dateValue,p.varcharValue,p.textValue FROM ({Edited}) x
            JOIN umbracoNode n ON n.id=x.nodeId JOIN umbracoPropertyData p ON p.versionId=x.versionId
            JOIN cmsPropertyType t ON t.id=p.propertyTypeId LEFT JOIN umbracoLanguage l ON l.id=p.languageId WHERE n.trashed=0
            """),
        // One row for each published language, or one without a language.
        ("PublishedItems", """
            SELECT n.uniqueId AS [key],n.[level],l.languageISOCode FROM umbracoDocument d JOIN umbracoNode n ON n.id=d.nodeId
            LEFT JOIN umbracoDocumentCultureVariation c ON c.nodeId=d.nodeId AND c.published=1
            LEFT JOIN umbracoLanguage l ON l.id=c.languageId WHERE d.published=1 AND n.trashed=0
            UNION ALL
            SELECT n.uniqueId,n.[level],l.languageISOCode FROM umbracoElement e JOIN umbracoNode n ON n.id=e.nodeId
            LEFT JOIN umbracoElementCultureVariation c ON c.nodeId=e.nodeId AND c.published=1
            LEFT JOIN umbracoLanguage l ON l.id=c.languageId WHERE e.published=1 AND n.trashed=0
            """),
    ];

    private sealed record Value(string Alias, string? Culture, string? Segment, object? Content);
    private sealed record Version(string? Name, Guid? Template, Dictionary<string, string?> Names, Value[] Values);

    /// <summary>What is left to publish once the applications have started, without the accounts the archive also holds.</summary>
    internal sealed record Waiting(ReinstallAccounts.Archive Data, HashSet<Guid> Items, ReinstallReport Report);

    /// <param name="items">The items the upgrade took from the site's own exports. The release's own items replace the site's.</param>
    /// <returns>The items that were public before the upgrade and could not be published again, also named in the report. An item with a
    /// draft keeps it, and is unpublished.</returns>
    internal static async Task<Waiting> RestoreAsync(IServiceProvider services, ReinstallAccounts.Archive data, HashSet<Guid> items,
        ReinstallReport report, ILogger logger, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        var defaultCulture = await provider.GetRequiredService<ILanguageService>().GetDefaultIsoCodeAsync();
        var templates = provider.GetRequiredService<ITemplateService>();
        var contents = provider.GetRequiredService<IContentService>();
        var elements = provider.GetRequiredService<IElementService>();
        var cultures = data.Optional("DraftCultures").ToLookup(row => row.Key());
        var properties = data.Optional("DraftProperties").ToLookup(row => row.Key());
        var unpublished = new Dictionary<Guid, string>();
        var restored = new HashSet<Guid>();
        // The working folder already holds the drafts. An export of the approved version would lose them if this start failed here.
        using var pause = provider.GetRequiredService<ISyncEventService>().ImportPause(true);
        foreach (var versions in data.Optional("DraftVersions").GroupBy(row => row.Key()).Where(item => items.Contains(item.Key)))
        {
            ct.ThrowIfCancellationRequested();
            if (versions.FirstOrDefault(row => row.Flag("published")) is not { } approved || versions.FirstOrDefault(row => row.Flag("current")) is not { } draft) continue;
            var change = Approved(approved, draft, cultures[versions.Key].ToArray(), properties[versions.Key].ToArray());
            if (change is null) continue;
            var template = change.Template is { } key ? (await templates.GetAsync(key))?.Id : null;
            var published = contents.GetById(versions.Key) is { } page ? Restore(contents, page, change, template, defaultCulture, logger)
                : elements.GetById(versions.Key) is { } element ? Restore(elements, element, change, null, defaultCulture, logger) : (bool?)null;
            if (published == true) restored.Add(versions.Key);
            else if (published == false) unpublished.Add(versions.Key, $"{approved["name"]} ({versions.Key})");
        }
        if (restored.Count > 0) logger.LogInformation("Kept the published version and the unpublished changes of {Count} pages and Library items.", restored.Count);

        var former = data.Optional("PublishedItems").GroupBy(row => row.Key())
            .Select(rows => new Public(rows.Key, rows.First().Number("level"), rows.Select(row => row["languageISOCode"]).OfType<string>().ToArray())).ToArray();
        var check = former.Where(item => items.Contains(item.Key) && !restored.Contains(item.Key) && !unpublished.ContainsKey(item.Key)).OrderBy(item => item.Level).ToArray();
        var wasPublic = former.Select(item => item.Key).ToHashSet();
        foreach (var batch in check.Chunk(200))
        {
            ct.ThrowIfCancellationRequested();
            Publish(contents, batch, page => contents.GetAncestors(page).Any(parent => !parent.Published && !wasPublic.Contains(parent.Key)));
            Publish(elements, batch, _ => false);
        }

        void Publish<T>(IPublishableContentService<T> service, Public[] batch, Func<T, bool> hidden) where T : class, IPublishableContentBase
        {
            var found = service.GetByIds(batch.Select(item => item.Key)).ToDictionary(item => item.Key);
            foreach (var former in batch)
            {
                if (!found.TryGetValue(former.Key, out var item) || item.Trashed) continue;
                var varies = item.ContentType.VariesByCulture();
                var missing = !varies ? [] : former.Cultures.Where(culture => item.IsCultureAvailable(culture) && !item.IsCulturePublished(culture)).ToArray();
                // Nobody saw a page below an unpublished one before the upgrade either.
                if ((varies ? missing.Length == 0 && item.Published : item.Published) || hidden(item)) continue;
                if (varies && missing.Length == 0) missing = item.IsCultureAvailable(defaultCulture) ? [defaultCulture] : item.AvailableCultures.ToArray();
                if (PublishNow(service, item, missing, logger)) restored.Add(item.Key);
                else unpublished.Add(item.Key, $"{item.Name} ({item.Key})");
            }
        }

        return new(new() { Version = data.Version, Tables = data.Tables.Where(table => Queries.Any(query => query.Name == table.Key)).ToDictionary() },
            [.. unpublished.Keys], report with {
                UnpublishedPages = [.. unpublished.Values],
                // uSync reports what it could not publish, such as a draft with an empty required field. The approved version is public again.
                FailedImports = [.. report.FailedImports.Where(failure => !restored.Any(key => failure.Contains(key.ToString(), StringComparison.OrdinalIgnoreCase)))],
            });
    }

    /// <summary>Tries once more to publish what the upgrade left unpublished, now that the applications have installed their own pages and lists.</summary>
    internal static Task<Waiting> RetryAsync(IServiceProvider services, Waiting waiting, ILogger logger, CancellationToken ct)
    {
        using var scope = services.CreateScope();
        var contents = scope.ServiceProvider.GetRequiredService<IContentService>();
        var elements = scope.ServiceProvider.GetRequiredService<IElementService>();
        // Somebody may have published an item in the meantime.
        var drafts = waiting.Data.Optional("DraftVersions").Select(row => row.Key()).ToHashSet();
        var items = waiting.Items.Where(key => !drafts.Contains(key)
            || ((IPublishableContentBase?)contents.GetById(key) ?? elements.GetById(key)) is not { Published: true }).ToHashSet();
        return RestoreAsync(services, waiting.Data, items, waiting.Report, logger, ct);
    }

    private sealed record Public(Guid Key, int Level, string[] Cultures);

    private static bool PublishNow<T>(IPublishableContentService<T> service, T item, string[] cultures, ILogger logger) where T : class, IPublishableContentBase
    {
        try
        {
            var result = service.SaveAndPublish(item, cultures);
            if (result.Success) return true;
            logger.LogDebug("Could not publish {Name} ({Key}): {Result}", item.Name, item.Key, result.Result);
        }
        catch (Exception error) { logger.LogWarning(error, "Could not publish {Name} ({Key})", item.Name, item.Key); }
        return false;
    }

    /// <summary>What the published version has that differs from the draft, or null when nothing a visitor sees does.</summary>
    private static Version? Approved(ReinstallAccounts.Row approved, ReinstallAccounts.Row draft, ReinstallAccounts.Row[] cultures, ReinstallAccounts.Row[] properties)
    {
        // The published version has a row for each published language, and the draft one for each language the item has.
        var names = cultures.Where(row => row.Flag("published")).ToDictionary(row => row.Text("languageISOCode"), row => row["name"], StringComparer.OrdinalIgnoreCase);
        var draftNames = cultures.Where(row => row.Flag("current")).ToDictionary(row => row.Text("languageISOCode"), row => row["name"], StringComparer.OrdinalIgnoreCase);
        Dictionary<(string, string?, string?), ReinstallAccounts.Row> Values(string version) => properties
            .Where(row => row.Flag(version) && (row["languageISOCode"] is not { } culture || names.ContainsKey(culture)))
            .ToDictionary(row => (row.Text("Alias"), row["languageISOCode"], row["segment"]));
        var before = Values("published");
        var after = Values("current");
        // Only what differs is written, so uSync's own import stands for every value the draft left alone.
        var values = before.Keys.Union(after.Keys).Select(id => (Id: id, Before: Content(before.GetValueOrDefault(id)), After: Content(after.GetValueOrDefault(id))))
            .Where(value => !Equals(value.Before, value.After))
            .Select(value => new Value(value.Id.Item1, value.Id.Item2, value.Id.Item3, value.Before)).ToArray();
        var renamed = names.Count == 0 ? approved["name"] != draft["name"] : names.Any(name => name.Value != draftNames.GetValueOrDefault(name.Key));
        if (values.Length == 0 && !renamed && approved["templateKey"] == draft["templateKey"]) return null;
        return new(approved["name"], approved["templateKey"] is null ? null : approved.Key("templateKey"), names, values);
    }

    private static object? Content(ReinstallAccounts.Row? row) => row is null ? null : ReinstallAccounts.PropertyValue(row);

    /// <summary>Whether the approved version is public again; null when the item is in the recycle bin.</summary>
    private static bool? Restore<T>(IPublishableContentService<T> service, T item, Version approved, int? template, string defaultCulture, ILogger logger)
        where T : class, IPublishableContentBase
    {
        if (item.Trashed) return null;
        var varies = item.ContentType.VariesByCulture();
        var published = !varies ? [] : approved.Names.Count > 0 ? approved.Names.Keys.Where(item.IsCultureAvailable).ToArray() : item.PublishedCultures.ToArray();
        // A property that began or stopped varying by language takes the value Umbraco itself carries over: the default language's.
        var values = approved.Values.Select(value => item.Properties.TryGetValue(value.Alias, out var property)
                ? property.PropertyType.VariesByCulture() == (value.Culture is not null) ? value
                : value.Culture is null ? value with { Culture = defaultCulture }
                : value.Culture.Equals(defaultCulture, StringComparison.OrdinalIgnoreCase) ? value with { Culture = null } : null
                : null)
            .OfType<Value>().Where(value => value.Culture is null || item.IsCultureAvailable(value.Culture)).ToArray();
        var draft = new Version(item.Name, null, published.ToDictionary(culture => culture, item.GetCultureName),
            values.Select(value => value with { Content = item.GetValue(value.Alias, value.Culture, value.Segment) }).ToArray());
        var draftTemplate = (item as IContent)?.TemplateId;

        void Write(T target, Version version, int? templateId)
        {
            if (varies) foreach (var (culture, name) in version.Names) target.SetCultureName(name, culture);
            else target.Name = version.Name;
            foreach (var value in version.Values) target.SetValue(value.Alias, value.Content, value.Culture, value.Segment);
            if (target is IContent page) page.TemplateId = templateId;
        }

        // Umbraco refuses to publish an item that waits for a release date, so a scheduled draft's dates step aside for the approved version.
        var schedule = new ContentScheduleCollection();
        foreach (var entry in service.GetContentScheduleByContentId(item.Id).FullSchedule) schedule.Add(new ContentSchedule(entry.Culture, entry.Date, entry.Action, entry.IncludeInvariantForVariant));
        if (schedule.FullSchedule.Count > 0) service.PersistContentSchedule(item, new ContentScheduleCollection());
        var restored = false;
        try
        {
            Write(item, approved with { Names = approved.Names.Where(name => published.Contains(name.Key, StringComparer.OrdinalIgnoreCase)).ToDictionary(), Values = values },
                template);
            var result = service.SaveAndPublish(item, published);
            restored = result.Success;
            if (!restored) logger.LogWarning("Could not publish the approved version of {Name} ({Key}): {Result}", draft.Name, item.Key, result.Result);
        }
        catch (Exception error) { logger.LogWarning(error, "Could not publish the approved version of {Name} ({Key})", draft.Name, item.Key); }
        item = service.GetById(item.Key)!;
        restored &= item.Published;
        // The import published the draft. Nobody approved it, so a visitor sees nothing rather than that.
        if (!restored && item.Published)
        {
            var result = service.Unpublish(item);
            if (!result.Success) throw new InvalidOperationException($"Could not unpublish the unapproved changes of {draft.Name} ({item.Key}): {result.Result}.");
            item = service.GetById(item.Key)!;
        }
        Write(item, draft, draftTemplate);
        var saved = service.Save(item);
        if (!saved.Success) throw new InvalidOperationException($"Could not restore the unpublished changes of {draft.Name} ({item.Key}): {saved.Result}.");
        if (schedule.FullSchedule.Count > 0) service.PersistContentSchedule(item, schedule);
        return restored;
    }
}
