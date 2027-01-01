using AurorisNet.AppBlocks.Publishing;
using Microsoft.Net.Http.Headers;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;

namespace UmbracoAppHost.Website;

/// <summary>A cached public page can show a menu, a text or a picture that changes without touching the page itself.</summary>
public sealed class NavigationUpdates
{
    private readonly TimeProvider clock;
    private readonly Lock refreshLock = new();
    private long validFromTicks;

    /// <summary>Reads the system clock.</summary>
    public NavigationUpdates() : this(TimeProvider.System) { }

    /// <summary>Reads <paramref name="clock"/>, which is the host's registered <see cref="TimeProvider"/> when it has one.</summary>
    public NavigationUpdates(TimeProvider clock) => this.clock = clock ?? throw new ArgumentNullException(nameof(clock));

    internal void Invalidate()
    {
        lock (refreshLock)
        {
            var now = clock.GetUtcNow().UtcTicks;
            Volatile.Write(ref validFromTicks, now - now % TimeSpan.TicksPerSecond + TimeSpan.TicksPerSecond);
        }
    }

    public void Register(HttpContext context)
    {
        var validFrom = new DateTime(Volatile.Read(ref validFromTicks), DateTimeKind.Utc);
        if (validFrom == DateTime.MinValue) return;
        // HTTP dates have whole-second precision. A conditional request in the second of the change
        // may hold an earlier menu with the same date. Send the body until the new date can be used.
        if (clock.GetUtcNow().UtcDateTime < validFrom)
        {
            if (context.Request.Headers.ContainsKey(HeaderNames.IfNoneMatch) || context.Request.Headers.ContainsKey(HeaderNames.IfModifiedSince))
                context.KeepOutOfCaches();
            validFrom = validFrom.AddSeconds(-1);
        }
        context.RegisterDependencyUpdateDate(validFrom);
    }
}

/// <summary>What a page shows from outside itself: the menu, and texts, templates, pictures and Library items it shares with other pages.</summary>
internal sealed class NavigationRefresh(NavigationUpdates updates) :
    INotificationHandler<ContentCacheRefresherNotification>, INotificationHandler<PublicAccessCacheRefresherNotification>,
    INotificationHandler<DictionaryCacheRefresherNotification>, INotificationHandler<TemplateCacheRefresherNotification>,
    INotificationHandler<MediaCacheRefresherNotification>, INotificationHandler<ElementCacheRefresherNotification>,
    INotificationHandler<LanguageCacheRefresherNotification>, INotificationHandler<DomainCacheRefresherNotification>
{
    internal static void Register(IUmbracoBuilder builder)
    {
        builder.AddNotificationHandler<ContentCacheRefresherNotification, NavigationRefresh>();
        builder.AddNotificationHandler<PublicAccessCacheRefresherNotification, NavigationRefresh>();
        builder.AddNotificationHandler<DictionaryCacheRefresherNotification, NavigationRefresh>();
        builder.AddNotificationHandler<TemplateCacheRefresherNotification, NavigationRefresh>();
        builder.AddNotificationHandler<MediaCacheRefresherNotification, NavigationRefresh>();
        builder.AddNotificationHandler<ElementCacheRefresherNotification, NavigationRefresh>();
        builder.AddNotificationHandler<LanguageCacheRefresherNotification, NavigationRefresh>();
        builder.AddNotificationHandler<DomainCacheRefresherNotification, NavigationRefresh>();
    }

    public void Handle(ContentCacheRefresherNotification notification) => updates.Invalidate();
    public void Handle(PublicAccessCacheRefresherNotification notification) => updates.Invalidate();
    public void Handle(DictionaryCacheRefresherNotification notification) => updates.Invalidate();
    public void Handle(TemplateCacheRefresherNotification notification) => updates.Invalidate();
    public void Handle(MediaCacheRefresherNotification notification) => updates.Invalidate();
    public void Handle(ElementCacheRefresherNotification notification) => updates.Invalidate();
    public void Handle(LanguageCacheRefresherNotification notification) => updates.Invalidate();
    public void Handle(DomainCacheRefresherNotification notification) => updates.Invalidate();
}
