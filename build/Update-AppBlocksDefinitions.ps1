[CmdletBinding()]
param(
    [string] $AppBlocksRoot = (Join-Path $PSScriptRoot '../../AurorisNet.Umbraco.AppBlocks'),
    [string] $Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot
$snapshots = @(Get-ChildItem "$repository/Migrations" -Directory -Filter '*-Current')
if ($snapshots.Count -ne 1) { throw 'Expected one Current install snapshot.' }
$exports = @(Get-ChildItem -Path (Join-Path $snapshots[0].FullName '*/uSync') -Directory)
$paths = [Collections.Generic.SortedSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$projects = @('src/AppBlocks', 'plugins/AccountPickers/src', 'plugins/AntiSpam/src', 'plugins/Attachments/src',
    'plugins/Documents/src', 'plugins/InteractiveReports/src', 'plugins/Schedules/src')
foreach ($project in $projects) {
    $manifest = Join-Path $AppBlocksRoot "$project/obj/$Configuration/net10.0/appblocks-definitions.txt"
    foreach ($path in Get-Content -LiteralPath $manifest) {
        if (!@($exports | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName $path) }).Count) { [void]$paths.Add($path) }
    }
}
[IO.File]::WriteAllLines((Join-Path $repository 'deployment/appblocks-definitions.txt'), [string[]]$paths, [Text.UTF8Encoding]::new($false))
