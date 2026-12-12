using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Events;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Services;

namespace UmbracoAppHost.Hosting;

internal sealed class UmbracoRelationWriter
{
    private readonly INotificationAsyncHandler<ContentSavedNotification>? asyncWriter;
    private readonly INotificationHandler<ContentSavedNotification>? writer;
    private readonly IContentService content;

    public UmbracoRelationWriter(IServiceProvider services, IContentService content)
    {
        this.content = content;
        // An imported page can link to a page that did not yet exist when Umbraco saved
        // its properties. Run Umbraco 18's own relation writer after all targets exist.
        // It exposes only the notification-handler contract. Calling that handler directly
        // avoids a second content version and avoids invoking unrelated save subscribers.
        static bool IsRelationWriter(object handler)
        {
            var type = handler.GetType();
            return type.Assembly == typeof(Umbraco.Cms.Infrastructure.Migrations.Install.DatabaseSchemaCreator).Assembly
                && type.GetConstructors().SelectMany(constructor => constructor.GetParameters())
                    .Any(parameter => parameter.ParameterType == typeof(Umbraco.Cms.Core.Persistence.Repositories.IRelationRepository));
        }
        asyncWriter = services.GetServices<INotificationAsyncHandler<ContentSavedNotification>>().SingleOrDefault(IsRelationWriter);
        writer = asyncWriter is null
            ? services.GetServices<INotificationHandler<ContentSavedNotification>>().SingleOrDefault(IsRelationWriter) : null;
        if (asyncWriter is null && writer is null)
            throw new InvalidOperationException("Cannot identify Umbraco's content relation writer for this version.");
    }

    internal async Task RebuildAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        for (var page = 0; ; page++)
        {
            ct.ThrowIfCancellationRequested();
            var items = content.GetPagedDescendants(Constants.System.Root, page, pageSize, out var total).ToArray();
            if (items.Length != 0)
            {
                var notification = new ContentSavedNotification(items, new EventMessages());
                if (asyncWriter is not null) await asyncWriter.HandleAsync(notification, ct);
                else writer!.Handle(notification);
            }
            if (items.Length == 0 || (page + 1L) * pageSize >= total) return;
        }
    }
}
