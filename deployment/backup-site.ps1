#Requires -Version 5.1
<#
.SYNOPSIS
    Backs up an AppHost site, running or stopped, or checks a backup made earlier.
.DESCRIPTION
    Works on Windows PowerShell 5.1 and PowerShell 7, for example from Task Scheduler. The application itself makes the
    copy, so every SQLite file is copied through SQLite and then checked. The backup holds the site's settings, keys and
    password hashes: keep it where only administrators can read it. Databases on a server are named and not copied.
    docs/backup-and-restore.md says how to put a backup back.
.EXAMPLE
    .\backup-site.ps1 -Destination E:\Backups -Keep 14
.EXAMPLE
    .\backup-site.ps1 -Verify E:\Backups\MyWebsite-20270104-080000
#>
[CmdletBinding(DefaultParameterSetName = 'Backup')]
param(
    [string] $Site,
    [string] $AppFolder = 'app',
    [Parameter(Mandatory = $true, ParameterSetName = 'Backup')] [string] $Destination,
    # How many of this site's backups to keep in the destination. 0 keeps them all.
    [Parameter(ParameterSetName = 'Backup')] [ValidateRange(0, 3650)] [int] $Keep = 0,
    [Parameter(Mandatory = $true, ParameterSetName = 'Verify')] [string] $Verify
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Windows PowerShell leaves $PSScriptRoot empty in a parameter's default value when it runs a script with -File.
if (!$Site) { $Site = $PSScriptRoot }
$app = Join-Path ([IO.Path]::GetFullPath($Site)) $AppFolder
$settings = @(Get-ChildItem -LiteralPath $app -Filter '*.runtimeconfig.json' -File -ErrorAction SilentlyContinue)
if ($settings.Count -ne 1) { throw "No published application found in $app. Pass -Site with the site folder." }
$assembly = $settings[0].Name -replace '\.runtimeconfig\.json$', '.dll'
if (!(Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'dotnet was not found on the PATH.' }

# Resolved against the caller's folder before the application starts in its own.
$location = (Get-Location -PSProvider FileSystem).ProviderPath
$arguments = if ($Verify) { @('--apphost-verify-backup', [IO.Path]::GetFullPath([IO.Path]::Combine($location, $Verify))) }
    else { @('--apphost-backup', [IO.Path]::GetFullPath([IO.Path]::Combine($location, $Destination)), '--apphost-backup-keep', "$Keep") }
Push-Location $app
try { & dotnet $assembly @arguments; $code = $LASTEXITCODE }
finally { Pop-Location }
exit $code
