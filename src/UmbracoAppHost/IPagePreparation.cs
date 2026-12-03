using Umbraco.Cms.Core.Models.PublishedContent;

namespace UmbracoAppHost;

/// <summary>Contributions from the current request before its theme renders.</summary>
public sealed class PagePreparation
{
    public string? Redirect { get; private set; }
    public bool KeepOutOfCaches { get; private set; }

    public void RedirectTo(string url) => Redirect ??= url;
    public void PreventCaching() => KeepOutOfCaches = true;
}

public interface IPagePreparation
{
    Task PrepareAsync(IPublishedContent page, HttpContext context, PagePreparation preparation);
}
