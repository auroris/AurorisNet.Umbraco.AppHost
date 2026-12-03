# uSync exports

The library ships a saved uSync export that a new site imports on its first start. This page
describes the export and the working folder, how to save a backoffice change into the export, and
how to deliver it to sites that already exist.

## The two folders

| Folder | Purpose |
|---|---|
| `Migrations/1.0.0-Current/uSync/` | The saved export, in source control. The library embeds it and copies it to the build output, so every host and build carries it. |
| `<instance>/uSync/` | The working folder of one instance: `reference/uSync/` for the reference website, `uSync/` in a site folder. uSync imports from it and exports every backoffice save to it. |

The host sets uSync's root folder to `<InstanceRoot>/uSync` after it has read the settings
files, so `uSync:Settings:RootFolder` in `appsettings.json` has no effect.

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

The result lists a count and up to five names and keys for each kind of missing item. It also reports the items recycled or set aside in the last completed reinstall. Run a full export under **Settings → uSync** and repeat the check to capture missing items. Media exports describe the media records. The uploaded files live in the site's
media folder.

## What the export holds

The saved export is an ordinary uSync export: `usync.config` beside `Content/`, `ContentTypes/`,
`DataTypes/`, `Dictionary/`, `Languages/`, `MediaTypes/`, `MemberTypes/`, `RelationTypes/` and
`Templates/`. Files keep their exported names and keys, so a file copied from a working folder
needs no editing.

- **Page types and templates.** Web Site, Web Page and their compositions, Report Page, and the
  template registrations. The Razor files themselves are in the library's `Views/` folder. In the
  backoffice, these types and the website grid are in the **Website** folder of Document Types
  and Data Types; Report Page and Paper report are in **Application**.
- **Languages.** English (`en`, the default) and French (`fr`, falling back to English).
- **Dictionary.** The 15 keys the templates use, each with an English and a French value.
  `Search URI` is `#` in both languages until a site supplies its search address.
- **Content.** The Data sources root with the **Recently changed pages report** definition. The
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
`DefinitionOwnershipTests`. Two definitions are in both places on purpose, listed in
`AppBlocksDefinitions.HostOwned`:

| File | What the host's copy adds |
|---|---|
| `DataTypes/ApplicationApplicationBlocks.config` | AppBlocks' Forms container grid, with the blocks a page grid offers here: Interactive Report, HTML, CSS and JavaScript. |
| `ContentTypes/paperreport.config` | The Paper report type with this host's default template and its place in the tree. |

When an AppBlocks schema changes either one, the tests fail until the host's copy carries the
change.

The library's defaults set `AppBlocks:Definitions:UpdateAtStartup` to `true`. A start therefore
resets each AppBlocks definition that the build changed since it was installed on the site, and
the log names them. The two definitions in the table are registered as the site's own, so the
export's copies stay as uSync imported them, at a start and when an administrator runs
**Settings → AppBlocks → Definitions → Reinstall**.

## First start

A fresh installation composes the AppHost export, registered theme libraries and application export before uSync runs. An application can change an AppHost item by shipping its changes under the same key. AppHost uses the handler’s uSync tracker to merge those changes. Languages match by ISO code. The combined export is staged in the instance working folder for the first-boot import.

The host also writes the views the library ships to the project's `Views/` folder before the
import, so Umbraco finds a Razor file for every template registration. At each later start it
rewrites a shipped view that differs from the library's; when theme libraries ship a view of the
same name, the last registered one's is the only one written. `_ViewImports.cshtml` is written only
when it is missing, and a project's other views are left alone.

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
pages, Library items, media, or changes to a shared AppHost item, add `-Release <release>` when
previewing and when selecting exact `-Path` values. The selected identities are appended to
`usync-ledger.jsonl` beside the project's export folder. Use `-Ledger <path>` to select the
committed ledger when the project keeps it elsewhere. Embed the ledger in the application or
theme assembly with a resource name ending in `.usync-ledger.jsonl`.
Items shipped by another assembly, conflicting keys, and deletion or rename markers are listed for
review. A selected template needs a project view that Git can include. Use `-WhatIf` to preview a
selection. uSync continues to handle export on save and import into the database.

For a **shared AppHost library definition**:

1. Make the change in the reference backoffice. uSync writes the item's file to
   `reference/uSync/`.
2. Copy that file to the same relative path in `Migrations/1.0.0-Current/uSync/`. When you copy the
   whole folder, leave out the paths that `deployment/appblocks-definitions.txt` lists, which
   uSync also writes there. Delete a file from the saved export when its item was deleted on
   purpose, because a copy leaves old files in place.
3. For new items run `./build/Update-USyncLedger.ps1 -Release <release>` to record their identities. Keep existing entries when an item is retired. Review the change and commit it with the ledger and any related code or view changes.

After building AppHost against a changed AppBlocks schema, run `./build/Update-AppBlocksDefinitions.ps1`. It regenerates the deployment list from the three package manifests and leaves the definitions owned by the Current export with AppHost. `DefinitionOwnershipTests` checks the result against the host ownership declarations.

`reset.ps1` compares the working folder with the saved export before it deletes anything. It
lists the files that were changed, added or removed in the working folder and asks before
discarding them. The comparison leaves out AppBlocks' definitions and
`ContentTypes/paperreport.config`, whose allowed templates the host rewrites at run time.

## A site takes each build's definitions

AppHost records the installed release fingerprint in `appHostInstallation`. When a new release changes the shipped definitions, copying its files and starting Umbraco starts the reinstall. An ordinary restart of the same release skips it.

| Item | During reinstall |
|---|---|
| Shipped pages, media and definitions | The incoming release replaces the working export for the same identity. If a site-owned file uses the incoming name, AppHost gives the release file a different name. |
| Retired items, including Library items | AppHost removes the working export when a participant's ledger or the previous manifest records the identity and the incoming release no longer supplies it. This also covers skipped releases and RC1 sites without a recorded manifest. |
| Shipped Library items | A site edit or deletion survives when the shipped definition matches the previous release or RC1 baseline. A changed item is replaced in full. |
| Site-owned Library items and definitions | Their working files are preserved. |
| Site-owned pages and media | The working uSync files supply their latest exported values. A missing export stops inspection. Earlier revisions are discarded. |
| A page whose parent or type was retired | AppHost moves the orphaned page to the recycle bin or preserves its file in the instance’s `uSync-set-aside` folder when its document type is unavailable. See **Settings → Health Check → AppHost**. |
| AppBlocks and application-owned data sources, lists and reports | Their installers recreate them as on a fresh installation. |
| Application database rows | Stay in the application database. The application runs its transition folders. |

The application receives `DefinitionsReadyNotification` once the import and AppBlocks definitions are available. Install the remaining application-owned items there.

Site owners should record any local changes they make to provided files. The developer maintains application changes in the deployment.

See [Update a site](deployment.md#update-a-site) for backup, inspection and recovery.
