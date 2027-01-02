# Login screen and backoffice

The library adds a Welcome dashboard to the backoffice, gives a site or theme library a way to
brand the login screen, stops Umbraco's telemetry reports, and files uploads by page. Its
backoffice extensions are in `src/UmbracoAppHost/wwwroot/App_Plugins/`.

## Welcome dashboard

The **Back Office Experience** package (`App_Plugins/BackOfficeExperience/`) registers a
**Welcome** dashboard in the Content section, ahead of Redirect URL Management, and removes
Umbraco's news dashboard.

The dashboard shows the `umbraco-recent-pages` Interactive Report under the heading **Latest
Changes**: the pages changed most recently, newest save first, ten rows to a page. Each row has
the page name, its full path in the content tree, the last editor and the save time, with an
**Edit page** link that opens the document in the same tab. Unpublished changes are included.
Search, sorting, filters and page size are the report's own controls.

The report reads through the backoffice routes `/umbraco/reports` and
`/umbraco/report-download`, which accept the backoffice session alone. It needs a user with
access to the Content section and lists only pages within the user's start nodes that the user
may browse. It is one of the [built-in reports](interactive-reports.md#built-in-reports), which
`AppBlocks:IncludeBackOfficeReports` turns on.

The welcome dashboard also displays a concise administrator-only warning banner when high-priority operational posture issues are active (such as a lingering `BreakGlass` password/debug sign-in, `Upgrade:ReportOnly`, unencrypted pre-upgrade SQLite backups, items without a uSync export, or unexpected DLLs in `app/`).

## Site Status & Operational Posture

The core package registers a **Site Status** dashboard under **Settings** (administrators only) showing runtime/hosting details, IIS mount info, deployed build ID and source repository commits (flagging builds with uncommitted changes), active plugins and themes, backup usage, and last reinstall notes.

Under **Settings → Health Check → AppHost**, the **Operational posture** check complements **uSync export coverage** by checking for left-on BreakGlass recovery settings, `Upgrade:ReportOnly`, `UnattendedUserPassword` still stored in `instance.json` (with a one-click removal action), unencrypted `.apphost/database-backups/*.sqlite.db` files, IIS/URL mismatches, unexpected DLLs in `app/`, an IIS application pool that stops when idle or restarts at odd hours, items without a uSync export, whether each correctly configured AppBlocks database opens (3 second timeout), and dependencies contributed by active plugins such as the Authentication plugin's external IdentityServer. Pressroom servers and connection configuration problems are reported by AppBlocks' own check under **Settings → Health Check → AppBlocks → Application blocks** (the **Documents** and **Connections** lines), so the Operational posture check does not repeat them.

## Brand the login screen

A site without branding shows Umbraco's own login screen. A site or a
[theme library](themes.md#a-theme-library) brands it through Umbraco's extension points, from a
package manifest that sets `allowPublicAccess` to `true` so the login page loads it before
sign-in.

**Logo and panel image.** Put the images under `wwwroot/umbraco/` and register them:

```csharp
builder.Services.AddLoginScreen(builder.Config, "mytheme/logo.svg", "mytheme/panel.jpg");
```

`AddLoginScreen` (`LoginScreen.cs`) sets `Umbraco:CMS:Content:LoginLogoImage`,
`LoginLogoImageAlternative` and `LoginBackgroundImage` to these paths, which are relative to
`wwwroot/umbraco/`. A setting the site configures itself keeps its value, so a theme brands a
site by default and the site can still replace an image. `LoginBackgroundImage` is the picture
inside the rounded panel beside the sign-in form, and the page background is set separately.

**Greeting.** Add a `localization` extension for each culture that replaces the greeting keys of
Umbraco's `login` section.

**Page background and sign-in panel.** Add an `appEntryPoint` extension whose script loads a
stylesheet. The login layout reads custom properties such as `--umb-login-background` from the
document root. The sign-in panel is inside the layout's shadow root, where page CSS has no
effect, so the script adopts a stylesheet into that root to style the panel. Set the background
on the shadow root's host in the same stylesheet: the sign-in view inside the backoffice
application uses another element, which does not read the background property.

## Telemetry

The library references
[`AurorisNet.Umbraco.DisableTelemetry`](https://github.com/auroris/AurorisNet.Umbraco.Utils/tree/main/DisableTelemetry),
pinned in `Directory.Packages.props`. Its composer registers itself. It removes Umbraco's
scheduled telemetry job, so the site sends no report at any telemetry level, completes installer
and upgrade reports on the server, and serves the news dashboard without fetching a remote feed.
The package's README lists its supported Umbraco releases.

## Page media

The library references
[`AurorisNet.Umbraco.PageMedia`](https://github.com/auroris/AurorisNet.Umbraco.Utils/tree/main/PageMedia),
whose composer registers itself. When an editor saves a page, it moves the files they have just uploaded
to the media root for that page into **Page Media**, in a folder that follows the page. Files that were
there before stay where they are. An install or an upgrade files nothing, and keeps the folders.

Set `PageMedia:Enabled` to `false` in `instance.json` or `appsettings.json` to turn it off. Its two media
types and its relation type then remain. To leave those out of a new site as well, add
`[assembly: DisableComposer(typeof(PageMedia.PageMediaComposer))]` to the site's project.

## Block previews

`App_Plugins/BlockPreviews.Host/` loads the preview styles for the block editors. See
[Block previews](block-previews.md).
