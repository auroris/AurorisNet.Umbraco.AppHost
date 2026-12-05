# Block previews

Editors see a rendered preview of each block in the Block Grid, Block List, Rich Text and Single
Block editors. Two mechanisms supply them, and this page describes how they share the editors
and how a site configures the Razor one.

| Blocks | Preview from |
|---|---|
| A site's own blocks with conventional Razor partials or view components | [`Umbraco.Community.BlockPreview`](https://github.com/rickbutterfield/BlockPreview), which renders the block's Razor view with its unsaved values. |
| AppBlocks' blocks: layouts, fields, forms, reports and the others | AppBlocks' own authoring views, which draw the block without running any form class, SQL or script. AppBlocks' [preview guide](https://github.com/auroris/AurorisNet.Umbraco.AppBlocks/blob/main/docs/site-integration.md#previews-in-the-backoffice) describes them. |

Both use Umbraco's `blockEditorCustomView` extension, so Umbraco keeps the action bar, sorting,
resizing, area creation and validation. The package's preview endpoints need a backoffice login.

## What the host sets up

- **AppBlocks' blocks are excluded from Razor previews.** `plugins/BlockPreviews/src/BlockPreviews.cs` adds
  the base AppBlocks assembly's element aliases and registered `IAppBlockPlugin` aliases to the package's
  `IgnoredContentTypes` for all four editors. A theme or plugin can ship a conventional block under
  `Schema/ContentTypes/` and use a Razor partial for its preview.
- **All four editors are on.** BlockPreviews enables `BlockGrid`, `BlockList`, `RichText` and
  `SingleBlock` on a managed site. Each editor loads the stylesheets supplied by the site's
  registered themes and any additional stylesheets configured for that editor.
- **Stylesheets follow the virtual path.** A root-relative stylesheet gets the site's
  `Umbraco:CMS:Hosting:ApplicationVirtualPath` in front, so a site at `/portal` loads
  `/portal/dist/css/site.css`. The same rule applies to the legacy singular `Stylesheet`, which loads first.
- **An empty selection stays empty.** When every element is excluded, the package's settings
  answer carries an empty `ContentTypes` list, which its client would read as "all types". The
  host turns that editor's previews off in the answer.
- **The shared grid partials render previews.** BlockPreviews supplies the
  `Views/Partials/blockgrid/` partials that keep nested areas editable. Pages supplies native
  Umbraco grid rendering as a fallback. Each block's plugin registers its own backoffice preview.
  The partials carry their spans and column counts in data attributes rather than style attributes.
  Each editor loads BlockPreviews' `/App_Plugins/BlockPreviews.Host/block-grid.css`, which sets the
  grid's custom properties from them, ahead of the theme stylesheets. A page links the same rules
  when it renders the partials, whichever theme it uses.

In a packaged host, disabling `BlockPreviewsPlugin` also removes the community package's MVC
actions and backoffice entry point from discovery. A host that configures the community package
independently can call `builder.Services.KeepAppHostCompanion<BlockPreviewApiController>()` before
adding AppHost to retain those native registrations.

## Settings

Use the package's `BlockPreview` section in the site's settings to choose content types, view
locations, stylesheets or editors:

```json
{
  "BlockPreview": {
    "BlockGrid": {
      "ContentTypes": ["heroBlock", "richTextBlock"],
      "Stylesheets": ["/css/my-theme.css"]
    },
    "RichText": { "Enabled": false }
  }
}
```

An explicit `ContentTypes` list takes precedence over the ignored list. Keep AppBlocks' aliases
out of it unless the site supplies preview views for them. A plugin with a preview of its own
adds its aliases to `IgnoredContentTypes`.

See the package's [configuration](https://github.com/rickbutterfield/BlockPreview/blob/v6/dev/docs/configuration.md)
and [view integration](https://github.com/rickbutterfield/BlockPreview/blob/v6/dev/docs/usage.md)
guides.

## Requirements for a site's own blocks

- The package needs generated models marked with `PublishedModel`. Use Umbraco's `InMemoryAuto`
  models mode, which the library's `Umbraco.Cms.DevelopmentMode.Backoffice` reference supports,
  or compile the generated models into the site's assembly and run with `ModelsMode` set to
  `Nothing`.
- A site that selects Umbraco's `Production` runtime mode must precompile its Razor views, as it
  must for page rendering.
- A layout partial with areas calls `GetPreviewBlockGridItemAreasHtmlAsync` from
  `Umbraco.Community.BlockPreview.Extensions`, so its children remain editable areas.

## Limits

A preview shows authoring content. It does not reproduce the page: the block is drawn with the
preview stylesheets alone, outside the page's layout. AppBlocks' previews fetch no business
data, so a field shows its authored label and default, and a report, schedule or attachments
block shows representative markup.

## Tests

`BlockPreviewTests` starts hosts at `/` and under `/portal`. It checks that the preview endpoints
need a backoffice login, that AppBlocks' aliases are excluded, and that Razor previews render
unsaved English and French values with their nested areas and prefixed stylesheets.

The frontend tests check that the preview entry point adds each selected stylesheet once. Set
`PREVIEW_TEST_ORIGIN` to a running site's base URL to also render a preview component with that
site's installed Umbraco modules and check the stylesheet inside its frame. Run from the repository root.

```powershell
./tests/test-frontend.ps1 -Plugin BlockPreviews
```

After building both themes, `node --test tests/ui/block-grid-geometry.browser.test.mjs` (with
`npm ci --prefix tests/ui`) lays the grid partials' markup out in Chromium under each theme and
Umbraco's bare grid rules, and expects the same geometry as the former style attributes.

To check dragging and layout in the backoffice, edit a block without publishing, move a child
between areas, and confirm that form controls in the preview stay disabled.
