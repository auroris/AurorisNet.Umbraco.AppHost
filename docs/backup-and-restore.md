# Backup and restore

`backup-site.ps1`, in every site folder, copies a running or stopped site. It works in Windows
PowerShell 5.1, so Task Scheduler can run it without anything else installed.

```powershell
powershell -ExecutionPolicy Bypass -File E:\Sites\MyWebsite\backup-site.ps1 -Destination F:\Backups -Keep 14
powershell -ExecutionPolicy Bypass -File E:\Sites\MyWebsite\backup-site.ps1 -Verify F:\Backups\MyWebsite-20270104-080000
```

Run it as an account that can read the site folder and write to the destination. The exit code
is 0 only when the backup is complete and every SQLite file in it is sound. Keep the backups on another disk or
server, where only administrators can read them: they hold password hashes, two-factor secrets,
settings and keys.

| In the backup | Contents |
|---|---|
| `instance/` | The site folder: settings, databases, keys, media and uSync files. Logs and the copies that earlier updates left are not included. |
| `app/` | The application, with files created through the backoffice. |
| `included/` | What `UmbracoAppHost:Backup:Include` lists: an array of files or folders, relative to the site folder or absolute. Use it for data that the site keeps elsewhere. |
| `backup.json` | Each file with its size and hash, where the included files belong, and the databases that are **not** in this backup. |

A SQL Server or Oracle database is named in the output and in `backup.json`, and is not copied.
Back it up with its own server's tools, as close in time as you can.

## Restore on the same server

1. Stop the application pool and wait for its worker to exit.
2. Move the damaged site folder aside. Do not copy a backup over it.
3. Copy `instance/` to the site folder's old place, and `app/` into it as `app`. Copy each folder
   under `included/` to the place that `backup.json` gives.
4. Restore the matching database on a server, if the site has one.
5. Run `setup-iis.ps1` with the values of the first setup. A copied folder does not carry the
   application pool's permissions.
6. Start the pool and open the site. `/healthz` answers `Healthy` once the site runs.

## Restore on another server

The sign-in keys in `data/keys` are encrypted for the application pool's identity on the server
that made them, so another server or another pool cannot read them, and the site stops at startup. Delete `data/keys` in the
restored copy before the first start. The site creates new keys, and everyone signs in again. A password
that AppBlocks saved for a connection or a print server is protected by the same keys, so enter
it again in the backoffice.

Then follow the steps above, and change the address in `instance.json` if it is different.

## Rehearse it

Restore a backup to another folder from time to time, with its own IIS site and its own copy of any
server database, and open a few pages. CI does this under IIS for every release with
`deployment/test-iis.ps1`.
