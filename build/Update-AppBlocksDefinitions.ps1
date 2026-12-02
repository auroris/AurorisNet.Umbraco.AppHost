[CmdletBinding()]
param(
    [string] $AppBlocksRoot = (Join-Path $PSScriptRoot '../../AurorisNet.Umbraco.AppBlocks'),
    [string] $Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot
$snapshots = @(Get-ChildItem "$repository/Migrations" -Directory -Filter '*-Current')
if ($snapshots.Count -ne 1) { throw 'Expected one Current install snapshot.' }
$export = Join-Path $snapshots[0].FullName 'uSync'
$paths = [Collections.Generic.SortedSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($package in 'AppBlocks', 'AppBlocks.Documents', 'AppBlocks.InteractiveReports') {
    $manifest = Join-Path $AppBlocksRoot "src/$package/obj/$Configuration/net10.0/appblocks-definitions.txt"
    foreach ($path in Get-Content -LiteralPath $manifest) {
        if (!(Test-Path -LiteralPath (Join-Path $export $path))) { [void]$paths.Add($path) }
    }
}
[IO.File]::WriteAllLines((Join-Path $repository 'deployment/appblocks-definitions.txt'), [string[]]$paths, [Text.UTF8Encoding]::new($false))
