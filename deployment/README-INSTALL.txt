AppHost Site — Quick IIS Install & Operations Guide
===================================================

Folder layout
-------------
  app\             Published application binaries (point IIS Physical Path HERE)
  instance.json    Site identity, credentials, connection strings and server settings
  data\            CMS database (SQLite by default), app databases, Data Protection keys
  media\           Uploaded media files
  uSync\           Site content/definition exports
  .apphost\        Run lock, build inventory, update backups, startup diagnostics

Prerequisites on Windows Server
-------------------------------
  1. Install the .NET 10 Hosting Bundle (ASP.NET Core Module V2 + .NET 10 Runtime).
  2. In IIS, enable Anonymous Authentication (and Windows Authentication for domain SSO).
  3. Run a pre-flight check from Windows PowerShell 5.1 (no PowerShell 7 required):
       powershell -ExecutionPolicy Bypass -File .\setup-iis.ps1 -CheckOnly

Install / Configure IIS (run elevated)
--------------------------------------
  Root site:
    powershell -ExecutionPolicy Bypass -File .\setup-iis.ps1 -IisSite "Default Web Site"

  Sub-path application (for example /portal):
    powershell -ExecutionPolicy Bypass -File .\setup-iis.ps1 -IisSite "Default Web Site" -ApplicationPath "/portal" -PublicUrl "https://intranet.example.org/portal/"

  Add -WhatIf to preview changes, or -SkipWindowsAuth if not using Windows SSO.

First sign-in
-------------
  1. Open the site in a browser. First startup installs Umbraco automatically.
  2. Sign in to /umbraco using UnattendedUserEmail and UnattendedUserPassword
     from instance.json.
  3. After confirming sign-in, remove UnattendedUserPassword via
     Settings -> Health Check -> AppHost -> Operational posture.

Troubleshooting & Status
------------------------
  - Run .\site-status.ps1 (Windows PowerShell 5.1) for lock status, version,
    uncommitted-build checks, stale DLLs, backups and configuration warnings.
  - If the browser shows "Site startup stopped", check:
      * .apphost\last-startup-failure.txt (exact paths, pool name and icacls commands)
      * Event Viewer -> Windows Logs -> Application (.NET Runtime) using the Reference ID
      * app\umbraco\Logs

Upgrading later
---------------
  1. Back up this entire site folder and any external SQL Server databases.
  2. Stop the IIS application pool and wait for the worker to exit.
  3. Run update-site.ps1 from the new release build folder:
       pwsh update-site.ps1 -Site <this-folder>
  4. Start the IIS application pool and open the site.
