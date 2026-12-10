# Plan: site conventions and people records

This plan covers the AppHost changes that let the RDAO Service Portal drop most of its startup and rendering code: `Program.cs` and `HostConfiguration.cs`'s schema and access registrations, the **Page link card** (`rdaoPageCard`), and the directory cache's writer (`RequestPeopleSelection`, `DirectoryCache.StoreAsync`, `UnitChoices`). The aim is a site that is uSync files, media and Office documents, with as little C# of its own as possible. AppBlocks' own part, the save shortcut, the return address and **Use my details**, is in AppBlocks' `docs/design/form-actions.md`.

- **Site schema by convention (H1).** A `Schema/<dialect>/` folder in the site project becomes the schema of the site's application database, with no code. A setting names the connection.
- **Members-only pages (H2).** A Web Page setting that keeps backoffice editors from bypassing Public Access on a branch.
- **Page link card (H4).** One card that links to a chosen page, beside the existing child-page cards.
- **Saving chosen people (H5).** Configuration beside the directory settings names a table; a People picker switch writes the chosen person to it. Unit suggestions need no new code.
- **Use my details on the People picker (H6).** AppHost's half of AppBlocks' Q4.

The items keep the letters they had in the first draft; H3, a site stylesheet and script, is dropped (see "Not in this plan"). AppHost keeps no backward compatibility before 1.0.0: no migrations, shims or fallbacks for older content or code. `Migrations/1.0.0-Base` mirrors `1.0.0-Current` for every definition change, as `Migrations/README.md` requires.

## Building against current AppBlocks

AppHost builds AppBlocks from source at `$(AppBlocksRoot)`, which defaults to `../AurorisNet.Umbraco.AppBlocks` (`Directory.Build.props`); `Directory.Packages.props` imports that checkout's `AppBlocks.Versions.props` for the Umbraco version. Nothing machine-specific is committed. In this container:

- `AppBlocksRoot` is set in the environment to a separate AppBlocks clone, which follows AppBlocks' `claude/fervent-bardeen-y7e9a2` branch, so AppHost builds do not share `bin` and `obj` with the AppBlocks checkout being edited. A symbolic link at the default path does not work: Razor's source generator then names `Html.cshtml`'s class `Html` and the build fails.
- `UseBreakGlassSource`, `UseIdentityServerSsoSource` and `UseIdentityServerDirectorySource` are `false`, as in CI.
- **Restore against NuGet fails with NU1107 on Umbraco 18.3.3** until the owner re-releases ApplicationVirtualPathFix, CultureFallback and DisableTelemetry without their Umbraco caps. Here they are packed from source into a local folder feed, named by a `nuget.config` outside the repository.

## Not in this plan

- **A site stylesheet and script (the first draft's H3).** Dropped. The portal uses the Web Site's existing **Code** tab: its CSS and JavaScript apply to every page under the site and travel in uSync. What remains of `portal.css` once the `rdao-*` blocks go is a few rules, and `form-ux.js` goes entirely with AppBlocks' form actions, so no site script is needed. The rules style portal blocks that anonymous visitors never see, so they need no signed-in condition.
- **Refreshing directory contacts on a staff request, and linking old submissions to a requester's sign-in.** Dropped: there will be no requests from before the next deployment (owner, 2026-12-10). A new picker selection rewrites the person's row (H5).
- **Records that span several tables in one save.** Deferred.
- **InteractiveReports parameters**, and the portal's report blocks (`rdaoReportFilter`, `rdaoManagementReport`, `rdaoCsvDownload`, `reporting.js`).
- **The Cases plugin's** server-side work: case workflow and deletion.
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
- **The connection.** `UmbracoAppHost:SchemaConnection`, a setting in the instance configuration beside the connection strings, names it. Without the setting it is `AppBlocksDb`, AppBlocks' default application connection (`ConnectionCatalog.ApplicationConnection`). AppHost registers `AddApplicationDatabase(name, schema)`; the `AppBlocks.sqlite.db` default file applies only to `AppBlocksDb`, and any other name without a connection string gets `<name>.sqlite.db`, as `AddApplicationDatabase` always does. Being the only application database, it also becomes the attachment store under AppHost's existing rule (`AppHostServices.SingleApplicationDatabase`). Data sources that name no connection use `AppBlocksDb`, so a site with another name sets the connection on its data sources, and `Cases:Connection` must name the same connection.
- **Where in the code.** `AddManagedSite` in `UmbracoAppHostExtensions.cs` registers it before the site's own connections callback (`THost.ConfigureConnections` or the callback given to `AddUmbracoAppHost`), so a site that registers the same name in code replaces it.
- **Without a `Schema` folder** nothing changes, and the setting is ignored.
- **Schema names.** `FromDirectory` names the schemas after their folders, `Schema` and `Views`, so their rows in `APP_SCHEMA` read `Schema/migrations/…` and `Views/…`. Whether an existing portal database's rows match is not checked: nothing from before the next deployment is kept, so installations are created afresh.
- **Publishing the site.** The package's `buildTransitive/AurorisNet.Umbraco.AppHost.props` gains a target that marks `Schema/**/*.sql` for publishing, so a site that references the package publishes its scripts with nothing in its project file. It is a target because the SDK's default items come after the props file, and the props file because the bundling script writes the package's `.targets` itself. A site that references AppHost's projects from source adds `<None Update="Schema\**\*.sql" CopyToPublishDirectory="PreserveNewest" />` itself; the guide says so.
- **A site still has a host class.** `AppHostStartup.RunAsync<Program>` needs a `Program : IUmbracoAppHost`, so a site with no registrations of its own keeps an empty one. The portal also keeps its `ConfigureEndpoints` redirect and its `AllowInBlockGrid` calls for its remaining blocks.

### What publishing refuses

Nothing new. A failed or changed script stops the first open of the connection, with AppBlocks' existing `ApplicationSchemaException`. A missing dialect folder does the same when that dialect is opened.

### What the portal changes

Moves its tables to `Schema/sqlite/migrations/` and `Schema/sqlserver/migrations/`, its report views and trigger to `Schema/Views/<dialect>/`, sets `UmbracoAppHost:SchemaConnection` to `WComptDoADb` in each installation, and deletes its `AddApplicationDatabase` call and `DatabaseSchema()`. Its connection string and its data sources' connection names stay as they are.

### Files

| File | Change |
|---|---|
| `src/UmbracoAppHost/UmbracoAppHostExtensions.cs` | The registration in `AddManagedSite`. |
| `src/UmbracoAppHost/AppHostProject.cs` | `SchemaConnectionSetting` and `SiteSchema(string projectRoot)`, which builds the schema or returns null. |
| `src/UmbracoAppHost/buildTransitive/AurorisNet.Umbraco.AppHost.props` | The publish rule. |
| `docs/databases.md` | **A database of your own** opens with the convention: the folders, the order, the connection and its setting, and the publish line for source references. The code route stays for a second database. |
| `src/UmbracoAppHost.Web` | Nothing: the reference site keeps its sample database in code. |
| Tests | `tests/UmbracoAppHost.Tests/DownstreamProjectTests`: the downstream project drops its `ConfigureConnections` and sets `UmbracoAppHost:SchemaConnection`; its `Schema/sqlite/migrations/0001-rows.sql` and `Schema/Views/sqlite/010-row-files.sql` create the table and a view that joins an attachment table on first open, record `Schema/migrations/0001-rows.sql` and `Views/010-row-files.sql`, and keep the attachments in the same database. A project without the folder has no site schema, and the connection defaults to `AppBlocksDb`. SQLite only; LocalDB is not available here, and SQL Server is reasoned about from the SQLite case. |

## H2. Members-only pages

### What the portal does today

`builder.Services.RequireMemberOnlyAccess(staff, deletion, doa-paper)` adds three page keys to `ProtectedPageAdmissionOptions.MemberOnlyPageKeys`. `EditorPageAdmission` then refuses to admit a backoffice editor past Public Access on those pages and their descendants, even one with Umbraco's Update permission, so only a member in the page's groups gets in.

### Behaviour

- **The setting.** The **Web Page** document type (`webPage`) gains **Members only** (`membersOnly`, true/false) on a new **Access** tab. Description: "Backoffice editors cannot open this page or the pages below it through Public Access unless they are signed in as a member it admits."
- **What it does.** `EditorPageAdmission.IsMemberOnly` answers true when the page or any published ancestor has **Members only** on, read from the published content cache along the page's path. It still answers true for a page whose Public Access admits any signed-in member, as now.
- **Removed.** `RequireMemberOnlyAccess`, `ProtectedPageAdmissionOptions.MemberOnlyPageKeys` and the key walk in `IsMemberOnly`.
- **Only Web Pages carry it**, so a branch is marked at a Web Page. A Paper report can sit under a Web Page (Reports allows it), so it is covered by its parent's setting.
- **The trust change.** Today the member-only list is in code. As a page property, any editor with Update and Publish permission on the branch can turn **Members only** off, publish, and then reach the branch as an editor: the bypass the setting exists to stop. The guide says so and names the mitigations: Umbraco's property permissions, which can hide or lock the property for a user group, or no Publish permission on the branch for editors who are not trusted with it. The owner accepted this on 2026-12-10.

### What the portal changes

Turns on **Members only** on **Staff**, which covers **Delete submissions** beneath it, moves the **DoA assignment record** paper report from the root to under **Staff** (it has its own Public Access entry with the same groups), and deletes the `RequireMemberOnlyAccess` call.

### Files

| File | Change |
|---|---|
| `Migrations/1.0.0-Current/Pages/uSync/ContentTypes/webpage.config`, and Base | The property and the tab. |
| `plugins/Authentication/src/EditorPageAdmission.cs`, `SignedInMemberAccess.cs` | Read the property; remove the key list and its extension method. |
| `docs/sign-in-and-accounts.md` | A section **Who a protected page admits**, which `application-blocks.md` already links to and which does not exist: members in the page's groups; backoffice editors with Update permission; not those editors on a members-only branch, and who can turn that off; the signed-in-member rule type. |
| `docs/application-blocks.md` | One sentence in **Protect a branch** pointing at **Members only**. |
| Tests | `tests/UmbracoAppHost.Tests/MembersOnlyPageTests`, on the reference site, which has both Pages and Authentication: an editor with Update permission is admitted to a protected page, refused on a page whose parent has **Members only**, and a member in the group is admitted to both. `FoundationFingerprintTests` values change with the definition. |

## H4. Page link card

### What the portal does today

`rdaoPageCard` (`PageCard.cshtml`): **Page** (required), **Label override**, **Description** and **Request action**. It links to the page, adding `?action=<request action>` when set, shows the label or the page's navigation title and the description, and renders nothing when the visitor cannot open the page. The portal places it with a column span of 4.

### Behaviour

- **The block.** **Page link card** (`appPageLinkCard`) in Pages, beside **Child page links** (`appChildPageLinks`), offered to both page grids as Child page links is (`PageGridBlock`). Properties:
  - **Page** (`page`, required, AppBlocks' page picker data type, which exists before Pages' own definitions are imported);
  - **Label** (`label`, optional): replaces the page's navigation title;
  - **Description** (`description`, optional);
  - **Query string** (`query`, optional): name and value pairs such as `action=transfer`, added to the link.
- **Column spans.** In the twelve-column page grids it takes 4 columns by default, so three cards fit a row as the portal's do, and an editor can choose 4, 6 or 12. `PageGridBlock` gains the column span and its options, which Pages passes to both grids' allowances.
- **What it renders.** One card in the child-page cards' markup and stylesheet (`page-cards.css`): `<div class="app-cards app-cards--single"><div class="app-card"><a href="…"><span class="app-card-title">…</span><span class="app-card-description">…</span></a></div></div>`. The stylesheet gains `.app-cards--single` (no grid, no bottom margin) and `.app-card-description`. No kind label: the card names its destination.
- **The link.** `ISiteNavigation.Url(page)` plus each pair of the query string, added with `QueryHelpers.AddQueryString`.
- **When it renders nothing.** When the page is not published, or the visitor cannot open it: Public Access lets them in, or the host's page admission does, as the child-page cards decide. Unlike them it also links to a page hidden from navigation, since an editor chose it. Like them it varies by visitor.
- **Both grids.** An AppBlocks block (`IAppBlockPlugin`, view `Views/Partials/ApplicationBlocks/PageLinkCard.cshtml`) for the Application grid, and a native grid view (`Views/Partials/blockgrid/Components/appPageLinkCard.cshtml`) for the Website grid, which renders natively. Both render one shared partial `Views/Partials/Pages/Card.cshtml`, as Child page links does with `Pages/Cards`.

### What publishing refuses

Through the block's `Validate`: a **Query string** that starts with `?`, contains `#`, or has a pair with no name: "Enter the query string as name=value pairs joined by &, without ? or #."

### Files

| File | Change |
|---|---|
| `Migrations/1.0.0-Current/Pages/Schema/ContentTypes/appPageLinkCard.config` (new), and Base; `plugins/Pages/src/usync-ledger.jsonl` | The element type, beside `appChildPageLinks.config`, and its ledger line. |
| `plugins/Pages/src/Application/PageLinkCardBlock.cs` (new), `PagesPlugin.cs`, `src/UmbracoAppHost/PageGridBlock.cs` | The block, its registrations and its column spans. |
| The three views above (new) | Rendering. |
| `plugins/Pages/src/wwwroot/App_Plugins/Pages/page-cards.css` | The two rules. |
| `plugins/Pages/src/wwwroot/App_Plugins/Pages/page-link-card.js` (new), `umbraco-package.json` | The backoffice preview, built like `child-page-links.js`: the label, or "Page link card", the description and the query string. It must match the Razor card. |
| `docs/application-blocks.md` | A row in the content blocks table. |
| Tests | `plugins/Pages/tests/WebPagesHttpTests`: the card renders with the page title, with a label and description, with a query string of two pairs, and nothing for a page the visitor cannot open; the refusals; the allowance's column spans. `DefinitionOwnershipTests` lists the new block with Child page links. |

## H5. Saving chosen people

### What the portal does today

- `RequestPeopleSelection`, an `IPeoplePickerSelectionObserver`, runs when a People picker's new selection passes save-time validation. For the picker whose identity field is `incumbentSid` it calls `DirectoryCache.StoreAsync`. The manager and previous-member pickers save nothing.
- `DirectoryCache.StoreAsync` writes the person to `ACTIVE_DIRECTORY` (`SID`, `DISPLAY_NAME`, `EMAIL`, `SN_PRI`, `TELEPHONE`, `CACHED_AT`): an `UPDATE` by SID, then an `INSERT` when no row changed, and the `UPDATE` again if the insert loses a race on the key. The service number is cleaned: spaces removed, upper-cased. The portal's forms and reports join this table for current names and numbers.
- `UnitChoices` serves the `requests.units` list: units parsed from the table's display names (`name@unit@service`), units filed on live cases, and an editor-maintained list in a data type, cached for a minute.

### Where it belongs

In AppHost's PeoplePicker plugin. The selection is a directory person with directory attributes, the observer seam already lives there, and AppBlocks' Umbraco Account Picker, whose accounts are Umbraco's own, has nothing to save.

### Behaviour

- **The settings.** In configuration, beside the other directory settings:
  - `Directory:SavedPeople:Connection`: the connection name, such as `WComptDoADb`;
  - `Directory:SavedPeople:Table`: such as `ACTIVE_DIRECTORY`, or `dbo.ACTIVE_DIRECTORY`;
  - `Directory:SavedPeople:Columns`: attribute to column, such as `"objectSid": "SID"`, `"displayName": "DISPLAY_NAME"`, `"mail": "EMAIL"`, `"extensionAttribute10": "SN_PRI"` and `"telephoneNumber": "TELEPHONE"`.

  All absent turns saving off for the site.
- **Checked at startup.** An AppHost startup check stops the site, with a message that names the setting, when:
  - some of the three are set and not all;
  - the table or a column is not a plain name (`[A-Za-z_][A-Za-z0-9_]{0,127}`, and for the table at most one schema prefix);
  - the columns do not map `objectSid` exactly once, or name a column twice;
  - the connection is not an application database (`ConnectionCatalog.IsApplicationDatabase`: registered with a schema, as H1 registers the site's connection), such as the Umbraco or attachments connection.

  The table and its columns are not checked against the database; a missing one fails the first write, below.
- **Which pickers save.** The **People picker** block (`appPeoplePicker`) gains **Save the chosen person** (`savePerson`, true/false), off by default. Only pickers with it on save, so the portal turns it on for the incumbent and leaves its manager and previous-member pickers off. Publishing refuses it on a site without the settings: "Saving chosen people is not set up on this site. Ask an administrator to set Directory:SavedPeople."
- **When it writes.** When a new or changed selection passes save-time validation, at the moment `IPeoplePickerSelectionObserver`s run, which is before the form's own save. A built-in observer, `PeoplePickerContactTable`, does it. A form save that then fails leaves the row written, as the portal's did; the row describes a real directory person either way.
- **What it writes.** The key column gets the person's SID. Each other column whose attribute is among the picker's **Returned attributes** gets the person's value for it, trimmed, with an empty value written as NULL. A column whose attribute the picker did not return is left unchanged on update and omitted on insert, so a picker that returns fewer attributes never blanks what another wrote.
- **Service numbers** are written as the directory gives them, trimmed. The portal's views compact them where they compare or show them (`REPLACE(UPPER(SN_PRI), ' ', '')`). The picker's **Normalize fields** still applies to the form's own fields and plays no part here.
- **How.** On the connection, as one statement each, with every value a parameter and every name quoted by the connection's dialect (`SqlDialect.Quote`): `UPDATE` by key; when it changes no row, `INSERT`; when the insert fails on a duplicate key, the `UPDATE` once more. This is `DirectoryCache.StoreAsync`.
- **When the write fails,** the save is refused with "The chosen person could not be recorded. Try again in a moment." on the picker's identity field (an unavailable `AccountPickerException`), and the cause is logged.
- **No timestamp column.** `CACHED_AT` has no reader in the portal; the portal drops it or gives it a default.

### What remains of the portal's directory cache

`DirectoryCache` cannot be deleted entirely. After this plan and H6 the portal still has, with no planned replacement:

- `ReadBySidAsync`, with which its form classes read the saved incumbent's name, service number and unit at save;
- `GetAsync`, with which its intake reads the signed-in requester by SID for the default unit and the case's requester contact, storing the requester's row when it is missing.

`StoreAsync` shrinks to that one caller. `RequestPeopleSelection`, `UnitChoices` and `RecordedUnits` go, and so does `CaseWorkflow.RefreshDirectoryContactsAsync`, with the staff action that calls it.

### Unit suggestions

They need no AppHost or AppBlocks code. A **List of values** with a SQL query on the same connection, used by a **Searchable select** with **Allow free text**, does what `UnitChoices` does. For the portal, its query is the union of:

- the units in the saved people's display names, `WHERE DISPLAY_NAME LIKE '%@%@%'`:
  - SQLite: with `p = rtrim(DISPLAY_NAME, replace(DISPLAY_NAME, '@', ''))` (the name up to its last `@`), `trim(substr(p, instr(p, '@') + 1, length(p) - instr(p, '@') - 1))`;
  - SQL Server: `LTRIM(RTRIM(SUBSTRING(DISPLAY_NAME, CHARINDEX('@', DISPLAY_NAME) + 1, LEN(DISPLAY_NAME) - CHARINDEX('@', REVERSE(DISPLAY_NAME)) - CHARINDEX('@', DISPLAY_NAME))))`;
- the units filed on live cases, as `UnitChoices.ReadRecordedAsync` selects them;
- the editor-maintained units, which move from the **RDAO: Additional units** data type to a table of the portal's.

`SELECT DISTINCT` and the list's row limit replace the in-memory set and its one-minute cache. `DISTINCT` is case-sensitive on SQLite, where `UnitChoices` merged spellings case-insensitively, so the SQLite query adds `COLLATE NOCASE` and an `ORDER BY`. These queries belong to the portal's content; the plan names them only to show that nothing more is needed. The tests below check the two expressions against the portal's sample names.

### What the portal changes

Sets `Directory:SavedPeople` in each installation, turns on **Save the chosen person** on the incumbent picker, compacts service numbers in its views, replaces the `requests.units` handler with a List of values, and deletes `RequestPeopleSelection`, `UnitChoices`, `RecordedUnits`, the contact refresh and `LinkDirectoryRequests`.

### Files

| File | Change |
|---|---|
| `Migrations/1.0.0-Current/PeoplePicker/Schema/ContentTypes/appPeoplePicker.config`, and Base | **Save the chosen person**. |
| `plugins/PeoplePicker/src/PeoplePickerSavedPeople.cs` (new) | The settings, their reading and the startup check. |
| `plugins/PeoplePicker/src/PeoplePickerSettings.cs`, `PeoplePickerBlock.cs`, `PeoplePickerPlugin.cs` | The switch and its refusal; register the check and `PeoplePickerContactTable`. |
| `plugins/PeoplePicker/src/PeoplePickerContactTable.cs` (new) | The observer and its statements. |
| `plugins/PeoplePicker/src/defaults.json` | Nothing: the settings have no defaults. |
| `docs/people-picker.md` | A section **Saving chosen people**, and the unit-suggestions note. |
| Tests | `plugins/PeoplePicker/tests/PeoplePickerContactTableTests`, on a SQLite file behind an application connection factory: a first selection inserts, a second updates, a column whose attribute the picker does not return keeps its value, an empty attribute writes NULL, a picker with the switch off writes nothing, and a write to a missing table refuses the selection with the message; each startup refusal and the publishing refusal; the SQLite unit expression against `Example J@4 WING HQ@CAF`, another unit and a name with no unit. |

## H6. Use my details on the People picker

AppBlocks' Q4 adds **Show a Use my details button** to account pickers, `AccountPickerSettings.UseMyDetails` and a virtual `AccountPickerSettings.OwnKey`. AppHost's People picker renders its own view, `Views/Partials/PeoplePicker.cshtml`, not AppBlocks' `AccountPickerBody.cshtml`, so it draws the button itself:

- the property `useMyDetails` (true/false) in its **Button and form fields** group, read by `PeoplePickerSettings.Read`;
- `PeoplePickerSettings` overrides `OwnKey` to return `user.Sid`, the key its selections use;
- `PeoplePicker.cshtml` draws `<button type="button" data-use-my-details>` after **Find** for a signed-in visitor when the property is on, in the picker's row and style. AppBlocks' `account-picker.js` handles it and hides it while the picker is not editable;
- the backoffice preview (`people-preview.js`) shows the button when the property is on, as the page does.

The endpoint and its checks are AppBlocks'. The portal turns it on for the incumbent picker on its intake forms.

| File | Change |
|---|---|
| `appPeoplePicker.config`, and Base | The property. |
| `plugins/PeoplePicker/src/PeoplePickerSettings.cs` | `UseMyDetails` and `OwnKey`. |
| `plugins/PeoplePicker/src/Views/Partials/PeoplePicker.cshtml` | The button. |
| `plugins/PeoplePicker/src/wwwroot/App_Plugins/PeoplePicker/people-preview.js` | The preview. |
| `docs/people-picker.md` | One sentence. |
| Tests | `plugins/PeoplePicker/tests/PeoplePickerTests`: the property is read, and `OwnKey` is the visitor's SID, or null without one, which the endpoint answers with 422. `tests/ui/people-picker.browser.test.mjs`, on the view's own markup: the button selects and fills the fields, a 422 shows its message, and a picker without the property has no button. AppBlocks' `AccountPickerHttpTests` cover the endpoint. |

## Order and checks

1. H1, H2, H4, H5, H6. Each is one commit on `claude/fervent-bardeen-y7e9a2`.
2. H6 needs AppBlocks' Q4. The AppBlocks clone that `AppBlocksRoot` names is moved to AppBlocks' branch before H6 is built.
3. Before each commit:
   - `dotnet build UmbracoAppHost.slnx` with the environment above;
   - the changed plugin's test project and `tests/UmbracoAppHost.Tests` with the filters `docs/developing.md` describes, and `tests/UmbracoAppHost.Reinstall.Tests` for fingerprint changes;
   - `tests/ui/people-picker.browser.test.mjs` for H6.
4. This container has no PowerShell, so `tests/test-changed.ps1`, `test-parallel.ps1` and `Update-USyncLedger.ps1` are replaced by the named projects and a hand-written ledger line. LocalDB is not available, so SQL Server suites are not run; both dialects' SQL is kept in step by reading.

## Decisions

The owner decided on 2026-12-10, adopting the review's recommendations:

1. **The site database is named by a setting** beside the connection strings, `UmbracoAppHost:SchemaConnection`, defaulting to `AppBlocksDb`.
2. **Members only is an editor-settable Web Page property**, with the trust change documented.
3. **No site stylesheet or script feature.** The portal uses the Web Site's Code tab.
4. **Saved people are configured beside the directory settings** and validated at startup, with a per-picker switch.
5. **Directory contact refresh and linking old submissions at sign-in are dropped.**
