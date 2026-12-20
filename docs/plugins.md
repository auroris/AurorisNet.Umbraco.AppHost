# AppHost plugins

`UmbracoAppHost.dll` contains all seven feature composers. Both package and source consumers can use Umbraco’s `[assembly: DisableComposer(typeof(...))]` to suppress a feature. The reference website enables all seven.

For example, disable block previews with `[assembly: DisableComposer(typeof(UmbracoAppHost.BlockPreviews.BlockPreviewsPlugin))]`.
Authentication composes Directory Accounts and BreakGlass, and Reports composes AppBlocks Interactive Reports. A site using one of these companions independently can register it in its own composer.

## Registration

A plugin implements `IComposer` and `IAppHostPlugin`. Its `Compose` calls `builder.AddAppHostPlugin(this)` and contributes anything the core reads during startup, including site-owned definitions, schemas, grid allowances and themes. The extension discovers embedded `Views/`, `Schema/` and `uSync/` from each enabled feature’s embedded directory. External plugins can embed these directories at the root of their own assembly. Give each static backoffice manifest a stable `id` and declare it on the composer with `[AppHostPackageManifest("id")]`. AppHost uses Umbraco’s composer selection to filter manifests, controllers and view components. Static asset URLs remain available in the aggregate package. Register services that decorate an existing implementation (and plugin-owned posture checks via `AddAppHostPostureCheck<T>()`) in `ConfigureServices`. Middleware and endpoint callbacks run after Umbraco’s website registrations and before host callbacks.

Use `[AppHostCompanion(typeof(Marker), "manifest-id")]` for a companion whose controllers and static manifests belong to the integration. Disabling the composer also removes those contributions. A host that configures the companion separately can keep its native discovery by calling `services.KeepAppHostCompanion<Marker>()` before adding AppHost. A composer can identify an explicit companion registration through the attribute's `RegisteredService` property.

A managed site loads the selected plugin's embedded `src/defaults.json` when its composer calls
`AddAppHostPlugin`. Put installation defaults for that feature there. The site's `instance.json`,
application settings and environment overrides take precedence. First-install checks run before
composer discovery and read core defaults and explicit site settings. A host that builds its own
Umbraco pipeline supplies its own configuration.

## Owners

| Plugin | Contribution |
|---|---|
| Pages | Page types, page entry views, link destinations, menus, page navigation and the authored sign-in page |
| WebsiteTheme | Website layout, styles, sign-in shell and print stylesheet |
| ApplicationTheme | Application layout, navigation shell, styles and print stylesheet |
| Authentication | Member and backoffice identity integration, directory settings, sign-in block and account endpoints |
| Reports | Report page, access policy, report defaults and welcome dashboard |
| PeoplePicker | Directory-backed account picker, schema, controller and assets |
| BlockPreviews | Backoffice block preview integration and registered theme stylesheets |

The core provides root selection, theme resolution, request preparation and presentation contracts. A theme takes visitor state, menus and sign-in rendering from those contracts. Keep a private view and its assets under the plugin that renders it. The host composes independent providers.

Contribute an element offered on pages by adding a singleton `PageGridBlock` instance in `Compose`. Pages places content blocks in both of its grids and form fields in the website grid’s form-field areas. A provider can set `GridConfiguration` to its native block editor settings, such as the label and available column spans. These apply when the element is first added. Editors keep any later changes. A provider can register its element with an AppBlocks grid independently.

Authentication supplies the optional `IMemberBackOfficeLink` service. Reports checks the current backoffice account directly. When a member signs in, Reports asks the registered link service for their associated backoffice account before checking its standing and groups. Authentication's link answers only with an account that may sign in: approved, not locked out, not retired and not an API user.

## Definitions

Store each owner’s installation material in `Migrations/<snapshot>/<Plugin>/`. Ship a stable GUID for each custom data type and use `Info/Folder` to place it in the owner’s backoffice folder. Prefer Umbraco’s supplied data types where their key and settings are available across the supported install configurations. Each plugin’s `src/usync-ledger.jsonl` records its historical identities. Core retains retired pre-split history and supplies the `usync.config` marker.

Managed installation composes plugin foundations, applies host overlays through uSync’s native merge tracker and fills remaining identities from ordinary theme libraries. An unmanaged host fills missing physical files when it first creates a working folder. The physical build output includes per-plugin inventories to distinguish shipped files from genuine host changes.

## Verification

Run `./tests/test-changed.ps1 -Base origin/main -Site` for the affected projects and frontends. `./tests/test-plugin-contracts.ps1` checks Razor paths and literal URLs for plugin assets. It also checks that a document type can install its data types, compositions, children and templates independently of sibling plugins. `./tests/test-frontend.ps1 -Plugin WebsiteTheme` installs, builds and tests one frontend in a temporary workspace with only that owner’s sources. A plugin’s tests can use a minimal host. Use the reference website where the subject of the test is composition across features.
