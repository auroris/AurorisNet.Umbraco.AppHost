#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string] $Release,
    [string] $Ledger,
    [string[]] $ItemFiles
)

$ErrorActionPreference = 'Stop'
$migrations = Join-Path $PSScriptRoot '../Migrations'
if (!$Ledger) { $Ledger = Join-Path $migrations 'usync-ledger.jsonl' }
if (!$PSBoundParameters.ContainsKey('ItemFiles')) {
    $snapshots = @(Get-ChildItem -LiteralPath $migrations -Directory -Filter '*-Current')
    if ($snapshots.Count -ne 1) { throw 'Expected one Current install snapshot.' }
    $export = Join-Path $snapshots[0].FullName 'uSync'
    $ItemFiles = @(Get-ChildItem -LiteralPath $export -Recurse -File -Filter '*.config' | Where-Object Name -ne 'usync.config' | ForEach-Object FullName)
}

# uSync resolves languages by ISO code. Its language Key attribute is synthetic.
$keys = [Collections.Generic.HashSet[guid]]::new()
$languages = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
if (Test-Path -LiteralPath $ledger) {
    foreach ($line in [IO.File]::ReadLines($ledger)) {
        $entry = ConvertFrom-Json -InputObject $line
        if ($entry.Kind -eq 'Language') { [void]$languages.Add($entry.Alias) }
        else { [void]$keys.Add([guid]$entry.Key) }
    }
}

$additions = [Collections.Generic.List[string]]::new()
foreach ($file in $ItemFiles | Sort-Object) {
    $item = ([xml][IO.File]::ReadAllText($file)).DocumentElement
    if ($item.LocalName -eq 'Empty') { throw "The release contains a uSync marker: $file" }
    $key = [guid]::Parse($item.GetAttribute('Key'))
    $alias = $item.GetAttribute('Alias')
    if ($item.LocalName -eq 'Language') {
        $alias = $item.IsoCode
        if (!$alias) { throw "Missing language ISO code in $file" }
        $added = $languages.Add($alias)
    } else {
        $added = $keys.Add($key)
    }
    if ($added) {
        $entry = [ordered]@{ Kind = $item.LocalName; Key = $key.ToString('D'); Alias = $alias; FirstRelease = $Release }
        $additions.Add((ConvertTo-Json -InputObject $entry -Compress))
    }
}
if ($additions.Count) {
    if ((Test-Path -LiteralPath $ledger) -and [IO.File]::ReadAllText($ledger) -match '[^\r\n]\z') {
        $additions[0] = [Environment]::NewLine + $additions[0]
    }
    [IO.File]::AppendAllLines($ledger, $additions)
}
Write-Output "Added $($additions.Count) uSync ledger entries."
