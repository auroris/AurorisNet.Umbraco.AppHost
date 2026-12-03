using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace UmbracoAppHost.Themes;

/// <summary>The optional MVC view component that renders a site's sign-in body inside any theme.</summary>
public sealed record SignInComponent(Type ComponentType)
{
    public static Task<IHtmlContent> RenderAsync(IViewComponentHelper components, HttpContext context, IPublishedContent page)
        => context.RequestServices.GetService<SignInComponent>() is { } signIn
            ? components.InvokeAsync(signIn.ComponentType, new { page })
            : Task.FromResult<IHtmlContent>(HtmlString.Empty);
}
