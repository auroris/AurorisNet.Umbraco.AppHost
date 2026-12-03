using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Core.Models.PublishedContent;

namespace UmbracoAppHost.Pages;

public sealed class AuthoredSignInPageViewComponent : ViewComponent
{
    public IViewComponentResult Invoke(IPublishedContent page)
        => View("~/Views/Partials/Pages/SignInPage.cshtml", page);
}
