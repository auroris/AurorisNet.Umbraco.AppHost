# uSync exports

The library ships a saved uSync export that a new site imports on its first start. This page
describes the export and the working folder, how to save a backoffice change into the export, and
how to deliver it to sites that already exist.

## The two folders

| Folder | Purpose |
|---|---|
| `Migrations/1.0.0-Current/<Plugin>/uSync/` | Source items owned and embedded by that plugin. Build and publish collect their files under `uSync/`. The top-level snapshot `uSync/` supplies the marker. |
| `<instance>/uSync/` | The working folder of one instance: `reference/uSync/` for the reference website, `uSync/` in a site folder. uSync imports from it and exports every backoffice save to it. |

The host sets uSync's root folder to `<InstanceRoot>/uSync` after it has read the settings
files, so `uSync:Settings:RootFolder` in `appsettings.json` has no effect. uSync reads its folders
relative to the content root, so the host writes that path relative to the content root, for example
`App_Data/UmbracoAppHost/uSync/` or `../uSync/`. A host that runs without a managed instance and sets
`RootFolder` itself must also give a relative path: uSync removes the leading `/` from an absolute
Linux path and then finds no files.

The library's defaults for uSync are:

| `uSync:Settings` | Default | Effect |
|---|---|---|
| `ExportOnSave` | `All` | Every save in the backoffice writes the item's file to the working folder. |
| `ImportOnFirstBoot` | `true` | A new database imports the working folder once. |
| `FirstBootGroup` | `All` | The first import takes definitions and content. |
| `ImportAtStartup`, `ExportAtStartup` | `None` | uSync's own startup import and export stay off. |

uSync records its first boot in the database and imports the whole folder only then. When the release changes, AppHost prepares a new first-boot import as part of reinstall. See
[A site takes each build's definitions](#a-site-takes-each-builds-definitions).

## Check page and media exports

Open **Settings → Health Check → AppHost → uSync export coverage**. The check compares the keys
of live pages (including drafts) and media with the item files in the instance's working folder.
The check includes Library elements. It skips recycled items, installer-owned nodes and shipped pages and media that the release will replace. A rename or delete marker on its own counts as a missing export.

The result lists a count and up to five names and keys for each kind of missing item. It also reports the items recycled, set aside or left unpublished in the last completed reinstall. Run a full export under **Settings → uSync** and repeat the check to capture missing items. Media exports describe the media records. The uploaded files live in the site's
media folder.

## What the export holds

The saved export is an ordinary uSync export: `usync.config` beside `Content/`, `ContentTypes/`,
`DataTypes/`, `Dictionary/`, `Languages/`, `MediaTypes/`, `MemberTypes/`, `RelationTypes/` and
`Templates/`. Files keep their exported names and keys, so a file copied from a working folder
needs no editing.

- **Page types and templates.** Web Site, Web Page and their compositions, Report Page, and the
  template registrations. Each plugin keeps the corresponding Razor files in its own `Views/` folder. In the
  backoffice, these types and the website grid are in the **Website** folder of Document Types
  and Data Types; Report Page and Paper report are in **Application**.
- **Languages.** English (`en`, the default) and French (`fr`, falling back to English).
- **Dictionary.** The 15 keys the templates use, each with an English and a French value.
  `Search URI` is `#` in both languages until a site supplies its search address.
- **Content.** The Data sources root. The Reports plugin supplies **Recently changed pages** through its built-in report configuration. The
  samples (the Sample Application, the Website theme demo, and the Orders data sources, report
  definitions and lists) are in the reference launcher's own export,
  `src/UmbracoAppHost.Web/uSync/`. [Websites, pages and blocks](application-blocks.md#sample-pages)
  lists them.

The export assigns no domains, and its pages have English content only. `/` serves the first
root page by sort order, which is the Sample Application, so keep the sort orders when adding
root pages. Assign domains to a Web Site to publish its languages at their own addresses.

Accounts, Public Access rules, application databases and uploaded media are outside the export.
Configure Public Access in each installation.

### Definitions that belong to AppBlocks

The form, field, layout and content blocks, the Interactive Report block, and the data source,
list and report definition types come from the `Schema/` folders of AppBlocks and its companions.
They are in the **AppBlocks** folder of Document Types and Data Types. AppHost registers the
People picker with the same schema installer. Two rules apply to uSync imports.

- Before any uSync import, `AppBlocksDefinitionImport` installs the definitions that are missing,
  so imported content finds its types on a first start. When that fails, the import stops. uSync
  then records the first boot as done, so reset the instance after fixing the cause.
- During an import, the host skips a file whose key is one of those definitions. A copy in a
  working folder therefore never replaces what AppBlocks installed.

Change those definitions in AppBlocks. A copy of one in the saved export fails
`DefinitionOwnershipTests`. Pages and Reports each register a `SiteOwnedDefinition` for an AppBlocks definition they customise.

| File | What the host's copy adds |
|---|---|
| `DataTypes/ApplicationApplicationBlocks.config` | AppBlocks' Forms container grid, with the blocks a page grid offers here: Interactive Report, HTML, CSS and JavaScript. |
| `ContentTypes/paperreport.config` | Reports sets the name, folder, root placement and its default TabularPaperReport document template. AppBlocks Documents discovers eligible installed templates through `PaperReportTemplates`. |

When an AppBlocks schema changes either one, the tests fail until the host's copy carries the
change.

AppBlocks reconciles each registered component's definitions with the live CMS during startup. The two definitions in the table are registered as the site's own, so the
export's copies stay as uSync imported them, at a start and when an administrator runs
**Settings → AppBlocks → Definitions → Reinstall**.

## First start

A fresh managed installation reads the core and registered plugin exports first. The application can override an item by shipping changes under the same key. AppHost uses the handler’s uSync tracker to merge them. Languages match by ISO code. Ordinary theme libraries supply any remaining items. AppHost stages the combined export in the instance working folder for the first-boot import.

A library adds a child type, a template or a composition to another package’s document type through a uSync XML fragment in `Relationships/ContentTypes/`: a plugin in its own snapshot, and any other library as an embedded folder beside its `uSync/`. Give the fragment the parent’s stable `ContentType` key and include its contributed `Structure/ContentType`, `Info/AllowedTemplates/Template` or `Info/Compositions/Composition` entries. AppHost adds these entries before host overrides, when both the library and the parent are present. A library registers all it embeds with `builder.AddAppHostLibrary(assembly)`. Added templates follow the parent’s own templates.

The merged child entries carry the sort positions from their source files. Umbraco stores the ordered children at consecutive indices, so a re-export can contain `0,1,2,3` where the sources specified `2,5,6,20`. When the order matches, plugin capture restores the parent’s original positions and leaves the contributed children and templates in their owners’ fragments. Moving a child across a contributed child requires review.

If a host sets `AppBlocks:Documents:AllowAllTemplates` to `false`, Reports supplies the TabularPaperReport template, which prints the rows and columns from the published data source. A paper report saved with the earlier ReportPage template uses the same table. Hosts can allow additional templates through their own paperReport export.

Before uSync imports template registrations, AppHost seeds the instance’s `data/templates/Views` directory from the selected libraries and site-authored views. For matching paths the site wins, followed by the last registered theme and the feature defaults.

Umbraco's installer creates English, so that its content cache can start before uSync runs. Set
`Umbraco:CMS:InstallDefaultData:Languages` to install other languages. uSync then imports the
saved language definitions, French included.

A failed first-boot import of a shipped item stops startup and leaves the release unrecorded. A failed import of the site's own item is listed in **Settings → Health Check → AppHost**.

## Save a backoffice change

For a **project's own saved export**, save the change in the development backoffice and run
these commands from the AppHost checkout. The first lists differences. The second copies the
selected working files, byte for byte, to the project's configured export.

```powershell
./capture-usync.ps1 -InstanceRoot D:/Sites/dev-instance
./capture-usync.ps1 -InstanceRoot D:/Sites/dev-instance -Path 'Dictionary/office-title.config','Templates/officelist.config'
```

Use the instance created by running the project from its checkout. Review the result in Git
and include the corresponding Razor view for a template. Applications use their own installers for items uSync cannot supply, including owned data sources, lists, reports and application page access.

The command reads the files uSync has already exported. It can promote existing project files
and new shared-definition files, including dictionary entries and templates. For release-owned
pages, Library items, media or a host override of a shared item, pass both `-Release <release>`
and `-Ledger <path-to-host-ledger>` when previewing and selecting exact `-Path` values. Capture
appends the selected identities to that ledger. Embed the ledger in the application or
theme assembly with a resource name ending in `.usync-ledger.jsonl`.
Items shipped by another assembly, conflicting keys, and deletion or rename markers are listed for
review. A selected template needs a project view that Git can include. Use `-WhatIf` to preview a
selection. uSync continues to handle export on save and import into the database.

To capture a **shared AppHost library definition**, use the reference instance.

1. Make the change in the reference backoffice. uSync writes the item's file to
   `reference/uSync/`.
2. Preview with `./capture-usync.ps1 -Owner <Plugin>`. Select the exact paths with `-Path` to write the owner’s source files, mirror the first release in Base and register the item identities in the plugin ledger. Use `-Owner Host` for new reference-site items.
3. Commit the source, ledger and any view together. Preserve item and property keys across moves and keep retired ledger entries. Each plugin owns its custom data types and may use the same display names as another plugin.

When capturing a plugin-owned grid, the running host's grid registrations identify blocks supplied by other features. Capture leaves those additions with their provider while retaining edits to the grid's own blocks.


The deployment scripts read definition ownership from the assemblies in the site's build output.

`reset.ps1` compares the working folder with the saved export before it deletes anything. It
lists the files that were changed, added or removed in the working folder and asks before
discarding them. The comparison leaves out AppBlocks' definitions and
`ContentTypes/paperreport.config`, whose allowed templates the host rewrites at run time.

## A site takes each build's definitions

AppHost records the installed release fingerprint in `appHostInstallation`. Changing the host release’s exports or its own plugin definitions starts the reinstall. Standalone AppBlocks package updates are applied by AppBlocks during normal Umbraco startup. An ordinary restart of the same release skips it. A site installed by a build whose recorded fingerprint also covered AppBlocks' own definitions has a different fingerprint, so its first start on a newer build upgrades it by reinstall once.

| Item | During reinstall |
|---|---|
| Shipped pages, media and definitions | The incoming release replaces the working export for the same identity. If a site-owned file uses the incoming name, AppHost gives the release file a different name. |
| Retired items, including Library items | AppHost removes the working export when a participant's ledger or the previous manifest records the identity and the incoming release no longer supplies it. This also covers skipped releases and RC1 sites without a recorded manifest. |
| Shipped Library items | A site edit or deletion survives when the shipped definition matches the previous release or RC1 baseline. A changed item is replaced in full. |
| Site-owned Library items and definitions | Their working files are preserved. |
| Site-owned pages and media | The working uSync files supply their latest exported values. A missing export stops inspection. Earlier revisions are discarded. |
| Unpublished changes to a published page or Library item | AppHost reads the published version and the draft from the original database. The published version is public again after the reinstall, and the draft waits on it as before, with its scheduled dates. An item whose published version can no longer be published, for example because the release made another field required, is left unpublished with its draft and listed in the report. |
| A page whose parent or type was retired | AppHost moves the orphaned page to the recycle bin or preserves its file in the instance’s `uSync-set-aside` folder when its document type is unavailable. See **Settings → Health Check → AppHost**. |
| AppBlocks and application-owned data sources, lists and reports | Their installers recreate them as on a fresh installation. |
| Application database rows | Stay in the application database. The application runs its transition folders. |

If a surviving site-owned page loses its sign-in or access-denied page, AppHost keeps the site closed and
retains the account export. Check the log for the page keys. Restore the missing page with its original
key in the release or the site's uSync export, then restart to retry the reinstall.

The application receives `DefinitionsReadyNotification` once the import and AppBlocks definitions are available. Install the remaining application-owned items there.

Site owners should record any local changes they make to provided files. The developer maintains application changes in the deployment.

See [Update a site](deployment.md#update-a-site) for backup, inspection and recovery.
