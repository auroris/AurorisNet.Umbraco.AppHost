# Plan: site conventions and people records

This plan covers the AppHost changes that let the RDAO Service Portal drop its startup and rendering code: `Program.cs` and `HostConfiguration.cs`'s schema and access registrations, `PortalPageContext`, the **Page link card** (`rdaoPageCard`), and the directory cache (`RequestPeopleSelection`, `DirectoryCache`, `UnitChoices`). The aim is a site that is uSync files, media and Office documents, with no C# of its own. AppBlocks' own part, pattern conditions and form actions, is in AppBlocks' `docs/design/condition-patterns-and-form-actions.md`.

- **Site schema by convention (H1).** A `Schema/<dialect>/` folder in the site project becomes the schema of the AppBlocks database, with no code.
- **Members-only pages (H2).** A Web Page setting that keeps backoffice editors from bypassing Public Access on a branch.
- **Site stylesheet and script (H3).** Two pickers on the Web Site whose files are added to every page for signed-in visitors.
- **Page link card (H4).** One card that links to a chosen page, beside the existing child-page cards.
- **Saving chosen people (H5).** A People picker option that writes the chosen person to a table. Unit suggestions need no new code.
- **Use my details on the People picker (H6).** AppHost's half of AppBlocks' Q4.

AppHost keeps no backward compatibility before 1.0.0: no migrations, shims or fallbacks for older content or code. `Migrations/1.0.0-Base` mirrors `1.0.0-Current` for every definition change, as `Migrations/README.md` requires.

## Building against current AppBlocks

AppHost builds AppBlocks from source at `$(AppBlocksRoot)`, which defaults to `../AurorisNet.Umbraco.AppBlocks` (`Directory.Build.props`); `Directory.Packages.props` imports that checkout's `AppBlocks.Versions.props` for the Umbraco version. Nothing machine-specific is committed. In this container:

- `AppBlocksRoot` is set in the environment to a separate AppBlocks clone, which follows AppBlocks' `claude/fervent-bardeen-y7e9a2` branch, so AppHost builds do not share `bin` and `obj` with the AppBlocks checkout being edited. A symbolic link at the default path does not work: Razor's source generator then names `Html.cshtml`'s class `Html` and the build fails.
- `UseBreakGlassSource`, `UseIdentityServerSsoSource` and `UseIdentityServerDirectorySource` are `false`, as in CI. CultureFallback and ApplicationVirtualPathFix are cloned beside AppHost, as CI clones CultureFallback; CultureFallback has no NuGet package.
- **The build only restores with `-p:UmbracoVersion=18.3.2`.** AppBlocks main pins Umbraco 18.3.3, but `AurorisNet.Umbraco.DisableTelemetry` 18.3.2.2, the newest on NuGet, and ApplicationVirtualPathFix's `main` both cap Umbraco at 18.3.2, so restore fails with NU1107. With the override the whole solution builds with no errors or warnings. AppHost's `main` has the same problem; it needs releases of those two packages for 18.3.3, which are outside this plan.

## Not in this plan

- **Records that span several tables in one save.** Deferred.
- **InteractiveReports parameters**, and the portal's report blocks (`rdaoReportFilter`, `rdaoManagementReport`, `rdaoCsvDownload`, `reporting.js`).
- **The Cases plugin's** server-side work: case workflow, contact refresh on staff request (`CaseWorkflow.RefreshDirectoryContactsAsync`), deletion, and linking old submissions at sign-in (`LinkDirectoryRequests`).
- The portal's other blocks (`rdaoDoaDetails`, `rdaoDeletionMode`, the DRMIS notice, the shared notice).
- The portal's own migration to these features. Each section ends with what the portal changes, so the plan can be checked against it, but those changes belong to the portal.

## H1. Site schema by convention

### What the portal does today

`HostConfiguration.ConfigureConnections` registers `WComptDoADb` as an application database whose schema is the release folders embedded in the site assembly: the tables (`Schema/<dialect>/` with run-once scripts under `migrations/`), then AppBlocks' attachment tables, then the views and trigger in `Schema/Reports/<dialect>/`, which read both. The views are a schema of their own because a schema's ensure scripts run before its run-once scripts, so on a new database views beside the tables would run before the tables exist.

### Behaviour

- **What AppHost looks for.** At startup, in the site's project root (`builder.ProjectRoot()`), a `Schema` folder.
  - `Schema/<dialect>/`, read with `ApplicationSchema.FromDirectory(Schema)`: the tables, as ensure scripts and run-once scripts under `migrations/`, following AppBlocks' rules for schema scripts.
  - Optionally `Schema/Views/<dialect>/`, read with `ApplicationSchema.FromDirectory(Schema/Views)`: views and triggers, as ensure scripts. `Views` is not a dialect name, so it cannot be mistaken for one.
- **The order.** The attachment tables (`AttachmentStore.Schema`), then the tables, then the views: the registered schema is `views.DependsOn(tables).DependsOn(AttachmentStore.Schema)`, or `tables.DependsOn(AttachmentStore.Schema)` without a views folder. This is the portal's order.
- **The connection.** `AppBlocksDb`, AppBlocks' default application connection (`ConnectionCatalog.ApplicationConnection`), registered with `AddApplicationDatabase(AppBlocksDb, schema, ConnectionCatalog.ApplicationDatabaseFile)`, so it keeps the same SQLite file and connection string rules. Data sources that name no connection already use it. Being the only application database, it also becomes the attachment store under AppHost's existing rule (`AppHostServices.SingleApplicationDatabase`).
- **Where in the code.** `AddManagedSite<THost>` in `UmbracoAppHostExtensions.cs` registers it before it calls `THost.ConfigureConnections`, so a site that still registers `AppBlocksDb` in code replaces it. `AppHostStartup.RunAsync` and `AddUmbracoAppHost<THost>` both take this path.
- **Without a `Schema` folder** nothing changes.
- **Schema names.** `FromDirectory` names the schemas after their folders, `Schema` and `Views`, so their rows in `APP_SCHEMA` read `Schema/migrations/…` and `Views/…`.
- **Publishing the site.** The package's `buildTransitive` gains `AurorisNet.Umbraco.AppHost.targets` with `<None Update="Schema\**\*.sql" CopyToPublishDirectory="PreserveNewest" />`, so a site that references the package publishes its scripts with nothing in its project file. A site that references AppHost's projects from source adds that line itself; the guide says so.

### What publishing refuses

Nothing new. A failed or changed script stops the first open of the connection, with AppBlocks' existing `ApplicationSchemaException`. A missing dialect folder does the same when that dialect is opened.

### What the portal changes

Moves its tables to `Schema/sqlite/migrations/` and `Schema/sqlserver/migrations/`, its report views and trigger to `Schema/Views/<dialect>/`, sets `ConnectionStrings:AppBlocksDb` in each installation in place of `WComptDoADb`, clears the connection name on its data sources, and deletes `ConfigureConnections` and `DatabaseSchema()`.

### Files

| File | Change |
|---|---|
| `src/UmbracoAppHost/UmbracoAppHostExtensions.cs` | The registration in `AddManagedSite<THost>`. |
| `src/UmbracoAppHost/AppHostProject.cs` | `SiteSchema(string projectRoot)`, which builds the schema or returns null. |
| `src/UmbracoAppHost/buildTransitive/AurorisNet.Umbraco.AppHost.targets` (new), `UmbracoAppHost.csproj` | The publish rule, packed beside the props. |
| `docs/databases.md` | **A database of your own** opens with the convention: the folders, the order, the connection, and the publish line for source references. The code route stays for a second database. |
| `src/UmbracoAppHost.Web` | Nothing: the reference site keeps its sample database in code. |
| Tests | `tests/UmbracoAppHost.Tests`: a site whose `UmbracoAppHost:ProjectRoot` holds `Schema/sqlite/migrations/0001-a.sql` and `Schema/Views/sqlite/010-v.sql` creates the table and a view that joins an attachment table on first open, records `Schema/migrations/0001-a.sql`, and uses `AppBlocksDb` for attachments; a site without the folder registers no schema. SQLite only; LocalDB is not available here, and SQL Server is reasoned about from the SQLite case. |

## H2. Members-only pages

### What the portal does today

`builder.Services.RequireMemberOnlyAccess(staff, deletion, doa-paper)` adds three page keys to `ProtectedPageAdmissionOptions.MemberOnlyPageKeys`. `EditorPageAdmission` then refuses to admit a backoffice editor past Public Access on those pages and their descendants, even one with Umbraco's Update permission, so only a member in the page's groups gets in.

### Behaviour

- **The setting.** The **Web Page** document type (`webPage`) gains **Members only** (`membersOnly`, true/false) on a new **Access** tab. Description: "Backoffice editors cannot open this page or the pages below it through Public Access unless they are signed in as a member it admits."
- **What it does.** `EditorPageAdmission.IsMemberOnly` answers true when the page or any published ancestor has **Members only** on, read from the published content cache along the page's path. It still answers true for a page whose Public Access admits any signed-in member, as now.
- **Removed.** `RequireMemberOnlyAccess`, `ProtectedPageAdmissionOptions.MemberOnlyPageKeys` and the key walk in `IsMemberOnly`.
- **Only Web Pages carry it**, so a branch is marked at a Web Page. A Paper report can sit under a Web Page (Reports allows it), so it is covered by its parent's setting.

### What the portal changes

Turns on **Members only** on **Staff** and **Delete submissions**, moves the **DoA assignment record** paper report from the root to under **Staff**, and deletes the `RequireMemberOnlyAccess` call.

### Files

| File | Change |
|---|---|
| `Migrations/1.0.0-Current/Pages/uSync/ContentTypes/webpage.config`, and Base | The property and the tab. |
| `plugins/Authentication/src/EditorPageAdmission.cs`, `SignedInMemberAccess.cs` | Read the property; remove the key list and its extension method. |
| `docs/sign-in-and-accounts.md` | A section **Who a protected page admits**, which `application-blocks.md` already links to and which does not exist: members in the page's groups; backoffice editors with Update permission; not those editors on a members-only branch; the signed-in-member rule type. |
| `docs/application-blocks.md` | One sentence in **Protect a branch** pointing at **Members only**. |
| Tests | `plugins/Authentication/tests`: an editor with Update permission is admitted to a protected page, refused on a page whose parent has **Members only**, and a member in the group is admitted to both. `FoundationFingerprintTests` values change with the definition. |

## H3. Site stylesheet and script

### What the portal does today

`PortalPageContext`, a tag helper component ordered after AppBlocks' page assets, adds `portal.css` at the end of the head and `form-ux.js` (deferred) at the end of the body, both with the request's CSP nonce. It does so only on a published page Umbraco routed, rendered for a signed-in visitor; the backoffice, paper reports and anonymous visitors get neither. AppBlocks' form actions replace `form-ux.js` and its hidden context element; the stylesheet remains, and a site may still want one script.

### Behaviour

- **The settings.** The **Site Presentation** composition (`sitePresentation`, Appearance tab), which only the Web Site uses, gains:
  - **Site stylesheet** (`siteStylesheet`) and **Site script** (`siteScript`), each a single media item of the **File** media type, through a new data type **Pages: Site file** (`Umbraco.MediaPicker3`, single, File only).
- **When they are added.** On a page whose nearest Web Site sets them, rendered as a published page Umbraco routed (the view's model is `IPublishedContent` and the request has `UmbracoRouteValues`), for a signed-in visitor (`User.Identity.IsAuthenticated`). These are `PortalPageContext`'s conditions.
- **How.** A tag helper component in Pages, `SiteFiles`, with `Order` 1 so it follows AppBlocks' component (order 0):
  - in the head: `<link rel="stylesheet" href="{media url}" nonce="…">`;
  - at the end of the body: `<script src="{media url}" defer nonce="…"></script>`;
  - each once per request. The nonce is `AppPageAssets.Nonce`. Media URLs change with each upload, so no version query is added.
- **File types.** The stylesheet is added only when the file ends in `.css`, the script only when it ends in `.js`; otherwise nothing is added. A media picker cannot be limited by extension, so the guide says this.
- **Deployment.** The files are media, so they travel with the site's media folder, as the office's Office documents do; uSync carries the media records.
- **Trust.** Whoever can edit the Web Site can run script for every signed-in visitor, which is already true of its Code tab. The guide says so beside the existing note on page code.

### What the portal changes

Uploads `portal.css` as a File and picks it; deletes `PortalPageContext`, its registration and `form-ux.js` once AppBlocks' form actions are in.

### Files

| File | Change |
|---|---|
| `Migrations/1.0.0-Current/Pages/uSync/ContentTypes/sitepresentation.config`, and Base | The two properties. |
| `Migrations/1.0.0-Current/Pages/uSync/DataTypes/PagesSiteFile.config` (new), and Base; `plugins/Pages/src/usync-ledger.jsonl` | The data type and its ledger entry. |
| `plugins/Pages/src/SiteFiles.cs` (new), `PagesPlugin.cs` | The component and its transient registration, as AppBlocks registers its own. |
| `docs/application-blocks.md` | A short section **Site stylesheet and script** after **Page CSS and JavaScript**: what they are for, signed-in visitors only, the extensions, and how they differ from the Code tab (a cached file; signed-in only). |
| Tests | `plugins/Pages/tests/WebPagesHttpTests`: a signed-in visitor gets both tags with the nonce, after AppBlocks' stylesheet links; an anonymous visitor gets neither; a `.txt` file adds nothing; a page under a site without the settings adds nothing. `FoundationFingerprintTests` values change. |

## H4. Page link card

### What the portal does today

`rdaoPageCard` (`PageCard.cshtml`): **Page** (required), **Label override**, **Description** and **Request action**. It links to the page, adding `?action=<request action>` when set, shows the label or the page's navigation title and the description, and renders nothing when the visitor cannot open the page. The portal places it with a column span of 4.

### Behaviour

- **The block.** **Page link card** (`appPageLinkCard`) in Pages, beside **Child page links** (`appChildPageLinks`), offered to both page grids as Child page links is (`PageGridBlock`). Properties:
  - **Page** (`page`, required, Pages' content picker data type);
  - **Label** (`label`, optional): replaces the page's navigation title;
  - **Description** (`description`, optional);
  - **Query string** (`query`, optional): name and value pairs such as `action=transfer`, added to the link.
- **What it renders.** One card in the child-page cards' markup and stylesheet (`page-cards.css`): `<div class="app-cards app-cards--single"><div class="app-card"><a href="…"><span class="app-card-title">…</span><span class="app-card-description">…</span></a></div></div>`. The stylesheet gains `.app-cards--single` (no grid, no bottom margin) and `.app-card-description`. No kind label: the card names its destination.
- **The link.** `ISiteNavigation.Url(page)` plus each pair of the query string, added with `QueryHelpers.AddQueryString`.
- **When it renders nothing.** When the page is not published, or the visitor cannot open it, decided as the child-page cards decide (`AppPageAccess.NavigationPagesAsync`). Like them it varies by visitor.
- **Both grids.** An AppBlocks block (`IAppBlockPlugin`, view `Views/Partials/ApplicationBlocks/PageLinkCard.cshtml`) and a native grid view (`Views/Partials/blockgrid/Components/appPageLinkCard.cshtml`), both rendering one shared partial `Views/Partials/Pages/Card.cshtml`, as Child page links does with `Pages/Cards`.

### What publishing refuses

Through the block's `Validate`: a **Query string** that starts with `?`, contains `#`, or has a pair with no name: "Enter the query string as name=value pairs joined by &, without ? or #."

### Files

| File | Change |
|---|---|
| `Migrations/1.0.0-Current/Pages/Schema/ContentTypes/appPageLinkCard.config` (new), and Base | The element type, beside `appChildPageLinks.config`. |
| `plugins/Pages/src/Application/PageLinkCardBlock.cs` (new), `PagesPlugin.cs` | The block and its registrations. |
| The three views above (new) | Rendering. |
| `plugins/Pages/src/wwwroot/App_Plugins/Pages/page-cards.css` | The two rules. |
| `plugins/Pages/src/wwwroot/App_Plugins/Pages/page-link-card.js` (new), `umbraco-package.json` | The backoffice preview, built like `child-page-links.js`: the label, or "Page link card", the description and the query string. It must match the Razor card. |
| `docs/application-blocks.md` | A row in the content blocks table. |
| Tests | `plugins/Pages/tests`: the card renders with the page title, with a label, with a description, with a query string (`?action=transfer`, and two pairs), and nothing for a page the visitor cannot open; the refusal. `DefinitionOwnershipTests` lists the new block with Child page links. |

## H5. Saving chosen people

### What the portal does today

- `RequestPeopleSelection`, an `IPeoplePickerSelectionObserver`, runs when a People picker's new selection passes save-time validation. For the picker whose identity field is `incumbentSid` it calls `DirectoryCache.StoreAsync`.
- `DirectoryCache.StoreAsync` writes the person to `ACTIVE_DIRECTORY` (`SID`, `DISPLAY_NAME`, `EMAIL`, `SN_PRI`, `TELEPHONE`, `CACHED_AT`): an `UPDATE` by SID, then an `INSERT` when no row changed, and the `UPDATE` again if the insert loses a race on the key. The service number is cleaned: spaces removed, upper-cased. The portal's forms and reports join this table for current names and numbers.
- `DirectoryCache` also reads the signed-in person for **Use my details** and refreshes contacts for staff (the Cases plugin's part).
- `UnitChoices` serves the `requests.units` list: units parsed from the table's display names (`name@unit@service`), units filed on live cases, and an editor-maintained list in a data type, cached for a minute.

### Where it belongs

In AppHost's PeoplePicker plugin. The selection is a directory person with directory attributes, the observer seam already lives there, and AppBlocks' Umbraco Account Picker, whose accounts are Umbraco's own, has nothing to save.

### Behaviour

- **The settings.** The **People picker** block (`appPeoplePicker`) gains a **Saved people** group:
  - **Connection** (`contactConnection`): the connection name, such as `AppBlocksDb`;
  - **Table** (`contactTable`): such as `ACTIVE_DIRECTORY`, or `dbo.ACTIVE_DIRECTORY`;
  - **Columns** (`contactColumns`): one `attribute=COLUMN` pair per line, such as `objectSid=SID`, `displayName=DISPLAY_NAME`, `mail=EMAIL`, `extensionAttribute10=SN_PRI` and `telephoneNumber=TELEPHONE`.
  
  All three empty turns saving off. It is per picker, as the portal saves only the incumbent.
- **When it writes.** When a new or changed selection passes save-time validation, at the moment `IPeoplePickerSelectionObserver`s run, which is before the form's own save. A built-in observer, `PeoplePickerContactTable`, does it. A form save that then fails leaves the row written, as the portal's did; the row describes a real directory person either way.
- **What it writes.** The person's attribute values, trimmed, with an empty value written as NULL. The `objectSid` column is the key. A column whose attribute is also mapped to a form field listed under **Normalize fields** gets the same spaces-removed, upper-cased value, so the portal's service number stays clean without another setting.
- **How.** On the connection, as one statement each, with every value a parameter and every name quoted by the connection's dialect (`SqlDialect.Quote`): `UPDATE` by key; when it changes no row, `INSERT`; when the insert fails on a duplicate key, the `UPDATE` once more. This is `DirectoryCache.StoreAsync`.
- **When the write fails,** the save is refused with "The chosen person could not be recorded. Try again in a moment." on the picker's identity field (an unavailable `AccountPickerException`), and the cause is logged.
- **No timestamp column.** `CACHED_AT` has no reader in the portal; the portal drops it or gives it a default.
- **Trust.** Whoever can edit the page chooses the table. That is the same trust boundary as the page's HTML and script, which the guide already states; the values written are always the directory's values for the chosen person, keyed by their SID.

### What publishing refuses

Through `PeoplePickerSettings.Validate` and the block's `ReadSettings`, with the picker's existing message style:

- one or two of the three settings set without the others: "Enter a connection, a table and columns to save chosen people, or leave all three empty.";
- a table or column that is not a plain name (`[A-Za-z_][A-Za-z0-9_]{0,127}`, and for the table at most one schema prefix): "Use plain table and column names.";
- columns without exactly one `objectSid=` line, a column named twice, or an attribute other than `objectSid` that is not among **Returned attributes**: "Map objectSid to the key column once, and map only returned attributes.";
- a connection that is not an application database (`ConnectionCatalog.IsApplicationDatabase`: registered with a schema, as H1 registers `AppBlocksDb` when the site has a `Schema` folder), such as the Umbraco or attachments connection: "Save chosen people to an application database." `PeoplePickerBlock` receives the connection catalog through its registration for this check.

The table and its columns are not checked at publish; a missing one fails the first write, as above.

### Unit suggestions

They need no AppHost or AppBlocks code. A **List of values** with a SQL query on the same connection, used by a **Searchable select** with **Allow free text**, does what `UnitChoices` does. For the portal, its query is the union of:

- the units in the saved people's display names, `WHERE DISPLAY_NAME LIKE '%@%@%'`:
  - SQLite: with `p = rtrim(DISPLAY_NAME, replace(DISPLAY_NAME, '@', ''))` (the name up to its last `@`), `trim(substr(p, instr(p, '@') + 1, length(p) - instr(p, '@') - 1))`;
  - SQL Server: `LTRIM(RTRIM(SUBSTRING(DISPLAY_NAME, CHARINDEX('@', DISPLAY_NAME) + 1, LEN(DISPLAY_NAME) - CHARINDEX('@', REVERSE(DISPLAY_NAME)) - CHARINDEX('@', DISPLAY_NAME))))`;
- the units filed on live cases, as `UnitChoices.ReadRecordedAsync` selects them;
- the editor-maintained units, which move from the **RDAO: Additional units** data type to a table of the portal's.

`SELECT DISTINCT` and the list's row limit replace the in-memory set and its one-minute cache. These queries belong to the portal's content; the plan names them only to show that nothing more is needed. The tests below check the two expressions against the portal's sample names.

### What the portal changes

Sets the three settings on the incumbent picker, replaces the `requests.units` handler with a List of values, and deletes `RequestPeopleSelection`, `UnitChoices`, `RecordedUnits` and the parts of `DirectoryCache` that only they and `PortalPageContext` use. What the Cases plugin takes over is its own concern.

### Files

| File | Change |
|---|---|
| `Migrations/1.0.0-Current/PeoplePicker/Schema/ContentTypes/appPeoplePicker.config`, and Base | The group and its three properties. |
| `plugins/PeoplePicker/src/PeoplePickerSettings.cs` | The settings, their parsing and the refusals. |
| `plugins/PeoplePicker/src/PeoplePickerBlock.cs`, `PeoplePickerPlugin.cs` | The catalog check; register `PeoplePickerContactTable`. |
| `plugins/PeoplePicker/src/PeoplePickerContactTable.cs` (new) | The observer and its statements. |
| `docs/people-picker.md` | A section **Saving chosen people**, and the unit-suggestions note. |
| Tests | `plugins/PeoplePicker/tests` with the fake directory and a SQLite application database: a first save inserts, a second with changed attributes updates, a normalized attribute is compacted, an empty attribute writes NULL, a write to a missing table refuses the save with the message, an unchanged selection writes nothing, and each refusal. The two unit expressions against `Example J@4 WING HQ@CAF` and a name with no unit, on SQLite. |

## H6. Use my details on the People picker

AppBlocks' Q4 adds **Show a Use my details button** to account pickers and a virtual `AccountPickerBlock.OwnKey`. AppHost's People picker:

- gains the property `useMyDetails` (true/false) in its **Button and form fields** group;
- overrides `OwnKey` to return `user.Sid`, the key its selections use.

The rest, the button, the endpoint and the checks, is AppBlocks'. The portal turns it on for the incumbent picker on its intake forms.

| File | Change |
|---|---|
| `appPeoplePicker.config`, and Base | The property. |
| `plugins/PeoplePicker/src/PeoplePickerBlock.cs` | `OwnKey`. |
| `docs/people-picker.md` | One sentence. |
| Tests | `plugins/PeoplePicker/tests`: `own=1` selects the signed-in member's directory entry; a member with no SID gets 422. `tests/ui/people-picker.browser.test.mjs`: the button fills the fields. |

## Order and checks

1. H1, H2, H3, H4, H5, H6. Each is one commit on `claude/fervent-bardeen-y7e9a2`, created from `origin/main`.
2. H6 needs AppBlocks' Q4. The AppBlocks clone that `AppBlocksRoot` names is moved to AppBlocks' branch before H6 is built.
3. Before each commit, with the environment above:
   - `dotnet build UmbracoAppHost.slnx -p:UmbracoVersion=18.3.2`;
   - the changed plugin's test project and `tests/UmbracoAppHost.Tests` with the filters `docs/developing.md` describes, and `tests/UmbracoAppHost.Reinstall.Tests` for fingerprint changes;
   - `tests/ui/people-picker.browser.test.mjs` for H6.
4. This container has no PowerShell, so `tests/test-changed.ps1`, `test-parallel.ps1` and `Update-USyncLedger.ps1` are replaced by the named projects and a hand-written ledger line. LocalDB is not available, so SQL Server suites are not run; both dialects' SQL is kept in step by reading.

## Decisions for the owner

1. **The site database is `AppBlocksDb`.** Recommended: data sources that name no connection already use it, and AppHost already makes the only application database the attachment store. The portal then renames its connection string from `WComptDoADb` in each installation. The alternative is a setting that names the connection, which the portal would set to `WComptDoADb`.
2. **Saving chosen people is set on the picker block**, so page editors choose the table, limited to application databases. Recommended, as it is consistent with AppHost's stated trust boundary for page code. The alternative is a site setting in `appsettings.json` naming the connection, table and columns, with only an on/off switch on the block.
3. **The site stylesheet and script are media files**, deployed with the media folder. Recommended, as the brief asks for pickers. The alternative, which needs no change, is the Web Site's existing Code tab, whose CSS and JavaScript are carried by uSync but are added inline for every visitor, signed in or not.
