AppHost Site — Quick IIS Install & Operations Guide
===================================================

Folder layout
-------------
  app\             Published application binaries (point IIS Physical Path HERE)
  instance.json    Site identity, credentials, connection strings and server settings
  data\            CMS database (SQLite by default), app databases, Data Protection keys, logs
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
  3. After confirming administrator sign-in, open Settings -> Health Check ->
     AppHost -> Operational posture and choose Remove initial password.
     When IIS has read-only access to instance.json, a server administrator
     must edit that file and remove only the UnattendedUserPassword property
     under Umbraco -> CMS -> Unattended. Keep the JSON valid and leave the
     app pool permissions unchanged. Run the check again to confirm the
     initial password warning has cleared.

Troubleshooting & Status
------------------------
  - Run .\site-status.ps1 (Windows PowerShell 5.1) for lock status, version,
    uncommitted-build checks, stale DLLs, backups and configuration warnings.
  - If the browser shows "Site startup stopped", check:
      * .apphost\last-startup-failure.txt (exact paths, pool name and icacls commands)
      * Event Viewer -> Windows Logs -> Application (.NET Runtime) using the Reference ID
      * data\logs

Backups
-------
  powershell -ExecutionPolicy Bypass -File .\backup-site.ps1 -Destination F:\Backups -Keep 14
  The site can keep running. Databases on a server need a backup of their own.

Upgrading later
---------------
  The update script needs PowerShell 7 (pwsh) on this server.
  1. Run backup-site.ps1, and back up any external SQL Server databases.
  2. Stop the IIS application pool and wait for the worker to exit.
  3. Run update-site.ps1 from the new release build folder:
       pwsh update-site.ps1 -Site <this-folder>
  4. Start the IIS application pool and open the site.
