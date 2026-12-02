#Requires -Version 7.0
# Development helper for copying definition files into a working export for a manual uSync import.
# For a release upgrade, keep the stopped site's original working export for AppHost's inspection.
[CmdletBinding(SupportsShouldProcess)]
param([Parameter(Mandatory)] [string] $Instance)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'deployment/SiteTools.ps1')
$Instance = [IO.Path]::GetFullPath($Instance)
$runtimePath = Join-Path $Instance '.apphost/runtime.json'
if (!(Test-Path -LiteralPath $runtimePath)) { throw "$runtimePath is missing. Start the host once on this instance, then run this again." }
if (Test-Path -LiteralPath (Get-SafePath $Instance '.apphost/upgrade/active.json')) { throw 'An upgrade by reinstall is in progress. Complete recovery before refreshing the working export.' }
$source = (Read-JsonFile $runtimePath).uSyncRoot
if (!(Test-Path -LiteralPath (Join-Path $source usync.config))) { throw "The library's export is missing from the host's build output: $source. Build the host, then run this again." }
$working = Join-Path $Instance uSync
# Refresh a working export only after the instance has completed its first installation.
if (!(Test-Path -LiteralPath (Join-Path $working usync.config))) { throw "The working uSync folder has not been filled yet: $working. The host's next start fills it from the current export." }
$copy = $PSCmdlet.ShouldProcess($working, "Copy the library's definition folders from $source")
$changed = @(Copy-SyncDefinitions $source $working -ListOnly:(!$copy))
$removed = @(Remove-AppBlocksDefinitions $working -ListOnly:(!$copy))
if ($removed.Count -gt 0) {
    Write-Host "$(if ($copy) { 'Removed' } else { 'Would remove' }) $($removed.Count) definition(s) that AppBlocks installs from ${working}:"
    $removed | ForEach-Object { Write-Host "  $_" }
}
if ($changed.Count -eq 0) { Write-Host "The definitions in $working match the library's export in $source."; return }
Write-Host "$(if ($copy) { 'Updated' } else { 'Would update' }) $($changed.Count) definition(s) in ${working}:"
$changed | ForEach-Object { Write-Host "  $_" }
if ($copy) {
    Write-Host 'In the development backoffice, open Settings > uSync, review the report, then import.'
}
