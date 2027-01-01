# Themes

A theme gives a Web Site its page layout, its sign-in layout and the styling of the blocks.
The library ships two, and a site adds its own by registering it. This page describes how a
theme is chosen, what one consists of, and how to package one as a library.

## The two themes

| Alias | Page layout | Sign-in layout | Print stylesheet | Look |
|---|---|---|---|---|
| `application` | `AppMaster.cshtml` | `AppSignIn.cshtml` | `/App_Plugins/PaperReports/application-print.css` | An application shell: a header with the account menu, a side menu, and regions with title bars. |
| `website` | `WebsiteLayout.cshtml` | `WebsiteSignIn.cshtml` | `/App_Plugins/PaperReports/website-print.css` | A small public site: a top bar with the menu, a sidebar and plain typography. |

WebsiteTheme and ApplicationTheme each embed their Razor layouts and partials. Each builds its own stylesheet and script. Pages renders the public page selected in the site’s member sign-in picker. A host with its own page model can register a `SignInComponent` for that selection. Authentication supplies the member sign-in block and its assets. [Frontend builds](../Frontend/README.md)

## How a page gets its theme

A page takes the theme of its nearest Web Site. `SiteThemeCatalog` resolves it in this order:

1. The site's **Theme** property (`theme`, on the Appearance tab), when it names a registered
   theme.
2. A caller’s explicit default or the template registered in a theme’s `SiteTemplates` list. WebsiteTheme names `WebsiteHome`, and ApplicationTheme names `ApplicationSite`.
3. The theme registered with `IsDefault`. WebsiteTheme supplies the built-in default. A replacement registered for that alias also applies here.
4. If the host has just one registered theme alias, its effective theme handles the page. A host with multiple themes needs a matching choice or a default.

A signed-in visitor gets the theme's page layout. Views that require sign-in, such as Report
Page, use the sign-in layout until the visitor signs in as a member. The layout renders the blocks on the public **Member sign-in page** selected on the site root.

## Register a theme

Register a `SiteTheme` with its alias and the file names of its two layouts, and an optional
print stylesheet for paper reports:

```csharp
builder.Services.AddSingleton(new UmbracoAppHost.Themes.SiteTheme(
    "custom", "CustomMaster.cshtml", "CustomSignIn.cshtml", "/css/custom-print.css"));
```

Enter the alias in a Web Site's **Theme** property to use it. A theme registered under the alias
`website` or `application` replaces that built-in theme for every site that uses it, with no
change to stored content.

The layouts supply the theme’s stylesheet and render the body. Use a distinct filename for a new layout or the existing filename to replace a packaged layout.

## Migrating existing Razor imports

AppHost updates the old generated `Views/_ViewImports.cshtml` on startup when its contents still match the generated version. Sites with a customised file can keep their own directives and move the following old injections into only the views that consume them.

| Previous global injection | Declaration for the consuming view |
|---|---|
| `@inject SiteVisitor Visitor` | `@inject UmbracoAppHost.Themes.IPageVisitor Visitor` |
| `@inject UmbracoAppHost.Website.SiteMenu SiteMenu` | `@inject UmbracoAppHost.Website.ISiteNavigation Navigation` |
| `@inject IDocumentNavigationQueryService NavigationQueryService` | Keep this Umbraco service where a view needs the content tree. |
| `@inject IPublishedContentStatusFilteringService PublishedStatusFilteringService` | Keep this Umbraco service where a view needs published content. |
| `@inject AurorisNet.AppBlocks.Blocks.AppPageAssets PageAssets` | Keep this AppBlocks service where a view registers assets. |
| `@inject Umbraco.Cms.Core.Services.ITemplateService TemplateService` | Keep this Umbraco service where a view resolves templates. |

The old generated file imported `UmbracoAppHost.Authentication`, `IdentityServer.Sso`, `UmbracoAppHost.Application`, `UmbracoAppHost.Website`, `AurorisNet.AppBlocks.Authentication` and `AurorisNet.AppBlocks.Publishing`. Move any required namespaces to the owning view or use a fully qualified type. A theme that renders the sign-in body can call `@await UmbracoAppHost.Themes.SignInComponent.RenderAsync(Component, Context, Model)`. A template that formerly passed `SiteThemeCatalog.Application` or `.Website` as an explicit default can call `catalog.ResolveForTemplate(Model, navigation, published, "ApplicationSite")` or use `"WebsiteHome"`. A host with a registered or custom `SiteTheme` can continue passing it to `ResolveForAsync`.

## What a theme styles

AppBlocks' block partials emit the same markup under every theme: Umbraco's block grid classes
and custom properties, which Umbraco's `umbraco-blockgridlayout.css` turns into columns, and the
hooks below. Each theme styles the hooks.

| Hook | Element |
|---|---|
| `ah-grid`, `ah-grid__item` | A grid of blocks: the page, and the inside of every area. `data-grid-columns` gives its width. A field with a width adds `ah-grid__item--width-N`. |
| `ah-layout`, with `ah-layout--full-width`, `--two-columns` or `--three-columns`, and `ah-layout--split-4-8`, `-6-6` or `-8-4` | A column layout. |
| `ah-area`, `ah-area--<alias>` | An area of a column layout. `data-area-col-span` gives its span. |
| `ah-region`, `ah-region--collapsible`, `ah-region--untitled`, `ah-region__header`, `ah-region__title`, `ah-region__body` | A region. A collapsible one is a `details` element whose `summary` is the title bar, so it folds without script. |
| `ah-rich-text` | The output of a Rich text block. |

The two themes style them in these files:

| Theme | Stylesheet | Columns stack |
|---|---|---|
| Application | `plugins/ApplicationTheme/Frontend/src/scss/_layouts.scss` | At 48rem and below, where the side menu becomes an overlay. |
| Website | `plugins/WebsiteTheme/Frontend/src/scss/_blocks.scss` | Below 48rem. |

Umbraco's own block grid partials, which a host template reaches through `Html.GetBlockGridHtmlAsync`, come from
Pages (or BlockPreviews, when it is selected). Like AppBlocks' views, they write no style attributes, so a nonce-based
Content Security Policy needs no `'unsafe-inline'`. Each span and column count is a data attribute, and the owning
plugin links its `block-grid.css` through AppBlocks' page assets to turn them into the `--umb-block-grid--` custom
properties. A theme only consumes those properties, as both bundled themes do in `site/_blockgridlayout.scss`.
Counts and spans above 24 and row spans above 12 lay out as AppBlocks' runtime.css does: a wider grid as 12 columns, a
wider span as a full row and a taller block as one row. The stylesheet reaches the head only when the grid renders before
its layout, as it does in a template that sets `Layout`.

Twelve grid tracks have eleven gaps whatever the blocks span, so both themes cap the column gap
at 3% of the grid's width. A fieldset in a narrow column then stays inside it.

Each theme owns the grid and form styles it uses. The bundled themes keep these files under their own `Frontend/src/scss/` directory. The forms stylesheet reads the tokens
`--ah-accent`, `--ah-radius`, `--ah-surface`, `--ah-surface-alt`, `--ah-border`, `--ah-ink`,
`--ah-muted`, `--ah-input-border` and `--ah-form-padding`, which the theme defines. AppBlocks'
[styling guide](https://github.com/auroris/AurorisNet.Umbraco.AppBlocks/blob/main/docs/site-integration.md#styling)
lists the `--app-` tokens of the blocks' own stylesheet.

Pages registers its child-page cards stylesheet whenever it renders a list. Themes can brand it with `--ah-accent`, `--ah-surface`, `--ah-muted`, `--ah-radius` and `--ah-border`. Set `--apphost-signin-accent` on the sign-in shell to brand Authentication’s sign-in block.

The address of a site's badge, from the page or its nearest ancestor with one, is `Model.BadgeUrl(Context.Request.PathBase)`.

## A theme library

A branded theme is a Razor class library with its own frontend build. Register it from an Umbraco composer.

```csharp
public sealed class MyThemeComposer : IComposer
{
    public void Compose(IUmbracoBuilder builder)
    {
        builder.AddSiteTheme(new SiteTheme(
            "website", "MyLayout.cshtml", "MySignIn.cshtml",
            Assembly: typeof(MyThemeComposer).Assembly,
            Login: new LoginBranding("mytheme/logo.svg", "mytheme/panel.jpg"))
        {
            SiteTemplates = ["WebsiteHome"],
            IsDefault = true,
        });
    }
}
```

- `SiteTheme` names the layouts, template choices and default. Specifying these choices lets this theme run independently of the bundled WebsiteTheme.
- `AddSiteTheme` registers the assembly’s embedded `Views/` and `uSync/` through `ThemeLibrary`, and its `Schema/` through `PackageDefinitions` when present. Set `GenerateEmbeddedFilesManifest` to `true` and embed the folders that this theme owns.
- Razor can read the embedded partials directly. Before uSync runs, AppHost writes the winning top-level templates to `data/templates/Views` under the instance root. Feature plugins provide the defaults. A site theme library can override one of those views. Within either group, the library registered last wins.
- When creating the working export, a plain theme library fills missing paths. A theme registered through `AddAppHostPlugin` contributes its export to the foundation.
- `Login` supplies the optional backoffice branding. [Login screen and backoffice](backoffice.md#brand-the-login-screen)

Serve the library's static files under paths of its own, so they do not replace the library's.
