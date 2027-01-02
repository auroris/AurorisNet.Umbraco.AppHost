# Deployment

This guide covers publishing the application, creating independent sites from the build, and
updating them. Every site created from one build runs the same application. Sites differ in
their database content and instance settings.

Run the scripts with PowerShell 7 (`pwsh`). Windows PowerShell 5.1 cannot run them, so keep the
`pwsh -File` prefix when starting them from that shell. That includes `update-site.ps1` on the server.
Only `setup-iis.ps1`, `backup-site.ps1` and `site-status.ps1` also run in 5.1. Publishing needs the SDK, Node.js version,
and sibling checkouts listed in [Developing](developing.md). A site needs only the
ASP.NET Core 10 runtime.

## Create a site

```powershell
pwsh -File new-site.ps1 -Name MyWebsite -Destination E:/Sites/MyWebsite
pwsh E:/Sites/MyWebsite/start-site.ps1
```

`new-site.ps1` publishes `src/UmbracoAppHost.Web` in Release configuration to
`artifacts/builds/<timestamp>-<commit>/` and creates the site from that build:

- `app/` receives the published application, with `InstanceRoot` in its `appsettings.json` set
  to the site folder.
- `instance.json` receives a new site identity, image signing key and administrator password,
  an HTTPS address on a random local port, and `Umbraco:CMS:Hosting:Debug` set to `false`.
  If the project publishes `app/instance.template.json`, the script copies missing settings
  from it, including entries inside existing sections. Generated values such as the site name
  and credentials take precedence. Keep the template free of secrets since it travels with the build.
- `uSync/` receives the saved uSync export.

The first start installs Umbraco and imports that folder. For the first sign-in at `/umbraco`,
use `UnattendedUserEmail` and `UnattendedUserPassword` from `Umbraco.CMS.Unattended` in
`instance.json`. Umbraco uses `UnattendedUserName` as the administrator's display name.

| Parameter | Use |
|---|---|
| `-Name` | Required. The site's name: letters, digits, `_` and `-`, starting with a letter or `_`. |
| `-Destination` | The site folder, which must not exist yet. Default: a folder named after the site in the current folder. |
| `-Build <folder>` | Creates the site from an existing build, without publishing. |
| `-Project`, `-Assembly`, `-MsBuildProperties` | Publish another project; see [Publish another project](#publish-another-project). |

Create every site with `new-site.ps1`. A copy of a site that has run carries its identity,
members, data and credentials with it.

### The build folder

A build folder is self-contained. Beside `app/` it holds copies of `new-site.ps1`,
`update-site.ps1`, `refresh-definitions.ps1` and the `deployment/` folder, and `build.json`,
which records the build id, the Umbraco version, the published project, its application
assembly and a hash of every file.

`build.json` also records what the build was made from. `sources` lists the checkout of the
published project and of every project it builds from source, such as sibling checkouts of this
library and AppBlocks. Each entry has the checkout's folder name, its commit, and
`workingTreeChanges`, which is `true` when files in it were changed or added since that commit.
`committed` is `true` when no checkout had such changes. A site's `.apphost/instance.json`
keeps the `sources` of the build it runs.

Release a build whose `committed` is `true`, so that its commits say exactly what it holds. The
scripts warn when they publish or install a build that holds uncommitted changes. They find
`git` on the `PATH` or in GitHub Desktop's installation, and a build made where neither is
there records no sources.

Pass `-Build <folder>` to create or update several sites from one publish. To work on a machine
without the checkout, copy the folder there and run the scripts inside it.

### Publish another project

A web project in another repository that references the library is published and replicated the
same way, and its sites run its own application.

| Parameter | Use |
|---|---|
| `-Project <project file>` | Publishes that project in place of `src/UmbracoAppHost.Web`. |
| `-Assembly <file>` | The application's file name, when it is not the project's name with `.dll`. |
| `-MsBuildProperties` | Properties for `dotnet publish`, such as `'-p:AppBlocksRoot=D:\src\AurorisNet.Umbraco.AppBlocks'`. They come after the script's own, so `-p:Configuration=Debug` replaces Release. |

The three apply when the script publishes. They are refused with `-Build` and inside a build
folder.

The build publishes the site's own views and export. AppHost seeds templates and partials under `data/templates/Views` in the instance. On first start the enabled features supply their embedded uSync definitions, followed by the site's export. The IIS app pool needs read access to the application and write access to the instance.

## The site folder

| Location | Contents |
|---|---|
| `app/` | The published application, identical in every site created from the build. |
| `app/appsettings.json` | Settings the operator can edit. Updates keep the file. |
| `instance.json` | The site's identity, credentials and settings. |
| `data/` | The Umbraco database, the application databases, the sign-in keys and the logs (`data/logs`). |
| `media/` | Uploaded media. |
| `uSync/` | The site's uSync folder: the saved export at creation, then the site's own exports and refreshed definitions. |
| `start-site.ps1` | Starts the site with Kestrel. IIS does not use it. |
| `setup-iis.ps1` | Windows PowerShell 5.1 script to verify prerequisites, configure IIS (app pool, physical path, Windows SSO and `/umbraco` auth), apply NTFS permissions, and set `UmbracoApplicationUrl`. |
| `backup-site.ps1` | Copies the running or stopped site, and checks such a copy. See [Backup and restore](backup-and-restore.md). |
| `site-status.ps1` | Read-only Windows PowerShell 5.1 diagnostic script showing lock state, version/commits, stale DLLs, backups, startup failures, and active recovery flags. |
| `default.htm` & `README-INSTALL.txt` | Root quick-start guide and a safeguard page if IIS is accidentally pointed at the site folder instead of `app/`. |
| `.apphost/` | The installed build's file list, the run lock (`run.lock` / `run.owner.json`), local startup failure report (`last-startup-failure.txt`), and update backups. |

SQLite paths are resolved from the site folder at run time, so a stopped site can be moved as a
whole. Put connection strings for other databases, identity server settings and secrets in
`instance.json` or in environment variables. A setting in `app/appsettings.json` replaces the
same setting in `instance.json`.

`start-site.ps1` runs the application recorded in `.apphost/instance.json` with Kestrel, at the
`Urls` address in `instance.json`. Pass `-Urls <address>` to use another.

The application holds `.apphost/run.lock` while it runs, under Kestrel and IIS alike. A second
start, an update or a reset of the same site stops with a message while the lock is held.

## Redirect HTTP to HTTPS

New sites write this setting to `instance.json` at creation or first startup.

```json
{
  "UmbracoAppHost": {
    "RedirectToHttps": false
  }
}
```

To enable redirects for the whole site, including the backoffice, change the value to `true`
and restart the site. On older sites, add the setting to `instance.json` to opt in.
AppHost returns a temporary HTTP 307 redirect that preserves the method, path and query string.
HSTS is configured separately.

The site needs both an HTTP binding to receive requests and a reachable HTTPS endpoint.
ASP.NET Core discovers the port from a single HTTPS binding. If a reverse proxy terminates TLS,
set the top-level `https_port` to the public HTTPS port (usually `443`) and configure forwarded
headers from the trusted proxy so AppHost sees the original request scheme.
[ASP.NET Core HTTPS redirection](https://learn.microsoft.com/en-us/aspnet/core/security/enforcing-ssl?view=aspnetcore-11.0#port-configuration)

To enable forwarded headers, set `UmbracoAppHost:ReverseProxy:KnownProxies` to an array of proxy IP addresses
or `KnownNetworks` in the same section to an array of CIDR networks. Set `AllowedHosts` to the exact public
hostnames without ports. `ForwardLimit` defaults to one trusted hop. AppHost processes X-Forwarded-For,
X-Forwarded-Proto and X-Forwarded-Host before the host's `ConfigureApp` hook and HTTPS redirection.
Leave `ASPNETCORE_FORWARDEDHEADERS_ENABLED` unset so ASP.NET Core does not apply a separate forwarding policy.

## Host a site in IIS

1. Install the .NET 11 Hosting Bundle on the server.
2. From an elevated Windows PowerShell 5.1 prompt inside the site folder, run the bundled setup script (use `-CheckOnly` to verify prerequisites first, or `-WhatIf` to preview changes):

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\setup-iis.ps1 -IisSite 'Default Web Site' -ApplicationPath '/portal' -PublicUrl 'https://intranet.example.org/portal/'
   ```

   This unblocks extracted files, creates/configures the application pool (`No Managed Code`, `Load User Profile = True`, `Overlapped Recycling = False`, always running, one restart a day at 03:00 or `-RecycleAt`), points the IIS application at `app/`, grants least-privilege NTFS permissions to `IIS AppPool\<PoolName>`, enables Anonymous and Windows Authentication while turning off IIS Windows challenges under `/umbraco` (retaining the `aspNetCore` handler), and sets `Umbraco:CMS:WebRouting:UmbracoApplicationUrl` in `instance.json`. Pass `-SkipWindowsAuth` if the site does not use Windows SSO. Every IIS setting goes into `applicationHost.config`, so the application's own `web.config` stays as it was built and updates keep the settings. Pass `-AppFolder` when the application is in a folder other than `app`.

   The pool stays running because Umbraco publishes scheduled pages, and AppHost and its applications do their background work, only while the site runs. The *Application Initialization* feature of IIS starts the site again after a restart without waiting for a visitor.

   To configure IIS manually instead: create the IIS site or application with `app/` as its physical path, set the application pool to `No Managed Code` with `Load User Profile = True`, `Disable Overlapped Recycle = True`, `Start Mode = AlwaysRunning`, `Idle Time-out = 0`, `Regular Time Interval = 0` and one `Specific Time`, set `Preload Enabled` on the application, enable **Anonymous Authentication** and **Windows Authentication**, turn IIS Windows challenges off under `<app>/umbraco` (keeping the `aspNetCore` handler), and set `Umbraco:CMS:WebRouting:UmbracoApplicationUrl` in `instance.json` to the full public address including any sub-path. If IIS is accidentally pointed at the site root instead of `app/`, `default.htm` displays a reminder to change the physical path to `app/`.

### Check that the site is up

`/healthz` answers `200 Healthy` while the site serves pages and its database answers, and `503` otherwise.
It needs no sign-in and says nothing else. Point a monitor at it. `UmbracoAppHost:HealthPath` moves it, and an empty value
removes it.

### Compression and browser caching

AppHost compresses scripts, stylesheets and other text files itself, so IIS needs no compression feature for them. It does not compress
pages, whose size could then give away what they hold. A file whose address has a version, as `asp-append-version="true"`
writes it, stays in the browser for a year, because a changed file gets another address.

### If the browser shows “Site startup stopped”

The website and backoffice show the same setup guide. Each numbered item describes something
the worker found wrong and how to correct it. After making the changes, stop the site's
application pool in IIS Manager, wait for its worker to exit, start the pool, and refresh.
This lets the old worker release its instance lock. A healthy site opens normally.

AppHost checks the instance settings, lock, interrupted updates, writable storage and actual
sign-in keys. Umbraco checks cover its effective cache, temporary uploads, logs, Views folder,
runtime-mode requirements and CMS database. On a new SQLite installation the check probes the
directory before Umbraco creates the database. On SQL Server it opens the configured connection
as the worker and checks whether missing CMS tables can be created. Applications can contribute
their own checks. Passing checks are omitted. If an early prerequisite prevents the remaining
checks from running, the page asks you to restart after fixing it.

For technical details, open **Event Viewer → Windows Logs → Application** and look for
**.NET Runtime** at the time of startup. The normal Umbraco log, when available, lives in
`data/logs` in the site folder by default. Kestrel also writes the failure to its console. IIS must be able
to launch ASP.NET Core to serve this page. If IIS itself reports a missing hosting module or
runtime, check the application's physical path and the .NET 11 Hosting Bundle first.

Stop the application pool before updating the site. Databases and media stay outside the
application's physical path.

To choose or reset the administrator's password, set `BreakGlass:AdminPassword` in
`app/appsettings.json` and save. The running site applies it without an IIS restart, unlocks the
account and removes its two-factor enrolment. With a new password, look for
`Administrator password applied` in the Umbraco log, sign in, remove the setting and
re-enrol two-factor authentication if used. This also recovers an installation that saved
the unattended administrator's email before a Data Protection error interrupted its password setup.

## Update a site

Before copying the new release over the site, make a backup with `backup-site.ps1`, and back up any
database on a server. Keep both until the upgrade completes and you verify that the site opens.
See [Backup and restore](backup-and-restore.md).
A site on Umbraco 18 first needs the changes in [Upgrading from 18](umbraco-updates.md#upgrading-from-18).
Keep a record of local edits to supplied files. The release replaces shipped pages and definitions.
A shipped Library item keeps its local edits or deletion when its supplied definition is unchanged.

```powershell
pwsh update-site.ps1 -Site E:/Sites/MyWebsite -WhatIf
# Stop the running site, then:
pwsh update-site.ps1 -Site E:/Sites/MyWebsite
pwsh E:/Sites/MyWebsite/start-site.ps1
```

Upgrade Umbraco and the packages in the checkout, check the result in the reference website,
then update the sites. The update script takes the following steps.

1. Takes the instance lock, resolves an interrupted update and checks the installed files.
   Operators may customize `app/appsettings.json`. Razor template hashes use Umbraco's newline
   and byte-order-mark normalization.
2. Publishes the application or reads the supplied build. Creation and updates compare the
   incoming application's paths and hashes to `build.json`, then verify the staged copy before
   applying site settings. A missing, changed or unlisted file stops installation.
3. Copies the site's settings and files created through Umbraco into the staged application. A conflict with a newly shipped file stops the update.
4. Moves the previous application to `.apphost/backups/`, installs the new application and replaces the deployment inventory. If this switch is interrupted, keep the site stopped and run the updater again.

You can also copy the new application files over the stopped site and start Umbraco directly. Startup compares the incoming release with the installed release. A due reinstall begins automatically. Use the working folder from the previous installation so AppHost can inspect the site’s exports. The default `ExportOnSave` is `All`, and AppHost writes any export that is missing while the site runs (`UmbracoAppHost:ExportMissing`, on by default). **Settings → Health Check → AppHost → uSync export coverage** lists what is still missing. `update-site.ps1` refuses to update a site with missing exports, because the new build would stop at its first start. `-SkipExportCheck` updates anyway.

To rehearse on a copy, set `UmbracoAppHost:Upgrade:ReportOnly` to `true`, start the incoming build and read `.apphost/upgrade/inspection.json`. Give the copy its own copy of the database, and change its connection strings, before you start it. Disable report mode for the actual reinstall. The deployment script’s `-WhatIf` checks files before deployment.

Each start decides from the CMS database what to do: the release recorded in `appHostInstallation`, whether Umbraco's tables exist, and whether an account export is waiting. If a start fails during an upgrade, correct the cause and start the site again. To go back instead, restore the pre-upgrade backups of the database and the site folder.

The account export is kept, encrypted, in `appHostInstallation` until the upgrade completes. AppHost drops Umbraco's tables and deletes its migration rows. On the first boot Umbraco installs fresh CMS tables and uSync imports the composed working folder. The built-in administrator keeps its sign-in, and any configured BreakGlass credentials apply. The site opens after accounts, access rules, application content and unpublished changes have been restored. A page with a draft keeps its published version for visitors and its draft for editors. If AppHost cannot publish that version again, it leaves the page unpublished rather than showing the draft, logs its name and lists it under **UnpublishedPages** in the uSync export coverage health check.

The addresses that Umbraco remembers for renamed and moved pages keep redirecting. Background jobs wait until the upgrade is complete. What an upgrade does not carry across:

- the earlier versions of a page. Its published version and its draft stay.
- the recycle bins.
- the audit trail.
- the notifications that editors asked for on a page.

Before the drop, AppHost copies an SQLite database to `.apphost/database-backups/Umbraco-<time>.sqlite.db`. The copy holds password hashes and two-factor secrets unencrypted. Delete it once the upgrade is verified, or keep it under the site's backup policy. On SQL Server it takes a copy-only backup in the server's own backup folder when the site's account may do that. When it may not, the start stops before it changes anything and shows a code. Back up the database, set `UmbracoAppHost:Upgrade:BackupTaken` to that code and start the site again. The code belongs to that release. `always` leaves the backups to you from then on.

To reinstall the current release, for example after deleting a required page, stop the site and run the following statement. On SQL Server use the site's database account, or qualify the table with that account's default schema. Start the site afterward.

```sql
UPDATE appHostInstallation SET release = NULL WHERE id = 1;
```

Members with a session from RC1 sign in again with their existing credentials. The new session identifies their cases and saved views by their permanent member key.

| The script stops when | Remedy |
|---|---|
| The site is running | Stop it, or stop its application pool. |
| The build runs another application than the site | Update with `-Project` and the site's own project, or `-Build` and a build of it. |
| The build's Umbraco version is older than the site's | Restore a matching database backup; do not downgrade. |

Database upgrades run at the site's next start. For a rollback after that point, restore the
pre-update site backup, including its working uSync folder and `.apphost` folder, together
with the matching databases. The directory under `.apphost/backups/` holds the previous
application files.

`update-site.ps1` takes the same `-Build`, `-Project`, `-Assembly` and `-MsBuildProperties` as
`new-site.ps1`.

### Upgrade an instance run from a project

Back up the stopped instance as above, rebuild the host project with the new release and start it. The same release comparison, inspection and recovery apply.

## Verify the scripts

| Script | What it checks |
|---|---|
| `deployment/test-sites.ps1` | Publishes a build, or takes `-Build`. Creates two sites in a temporary folder, starts both, updates one, checks what the update keeps and refreshes, and starts the updated site. Run from the checkout, it then rehearses a release: it publishes a second build with one changed dictionary text, updates the site with it, and checks that the started site shows the new text. |
| `deployment/test-update-recovery.ps1` | Stops copies of `update-site.ps1` at each rename of an update and of its recovery, using small generated builds and no `dotnet`, and checks that the next run installs the new build with the site's own uSync files and that `reset.ps1` refuses and changes nothing while an update's journal exists. |
| `deployment/test-iis.ps1 -OutputRoot <new folder>` | Needs IIS and an elevated prompt. Sets up a site with `setup-iis.ps1`, checks Windows sign-in and the pool, makes a backup, restores it and updates the site. CI runs it. |
| `deployment/test-startup.ps1 -Project <project file> -ContentRoot <temporary folder> -Reset` | Starts a built host over HTTP on a separate instance and runs the reset script against it. |
| `deployment/test-downstream.ps1` | Creates a project that references the library in a temporary folder, with its own export, template, data source and paper report. Starts it without the samples, delivers a changed library view and definition through a rebuild and `refresh-definitions.ps1`, then resets the instance. |

`test-sites.ps1` and `test-downstream.ps1` take `-MsBuildProperties`.
