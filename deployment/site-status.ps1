#Requires -Version 5.1
<#
.SYNOPSIS
    Read-only diagnostic summary of an AppHost site folder.
.DESCRIPTION
    Works on Windows PowerShell 5.1 and PowerShell 7. Inspects lock status, build provenance,
    file/DLL drift, startup failure reports, backups, disk headroom, and left-on recovery flags.
#>
[CmdletBinding()]
param(
    [string] $Site,
    [switch] $VerifyHashes,
    [switch] $Json
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Windows PowerShell leaves $PSScriptRoot empty in a parameter's default value when it runs a script with -File.
if (!$Site) { $Site = $PSScriptRoot }

function Format-Size([long] $Bytes) {
    if ($Bytes -ge 1GB) { return ('{0:N1} GB' -f ($Bytes / 1GB)) }
    if ($Bytes -ge 1MB) { return ('{0:N1} MB' -f ($Bytes / 1MB)) }
    if ($Bytes -ge 1KB) { return ('{0:N1} KB' -f ($Bytes / 1KB)) }
    return "$Bytes B"
}

function Get-NestedValue($Obj, [string[]] $Path) {
    $current = $Obj
    foreach ($segment in $Path) {
        if ($null -eq $current) { return $null }
        $prop = $current.PSObject.Properties[$segment]
        if ($null -eq $prop) { return $null }
        $current = $prop.Value
    }
    return $current
}

function Get-Sha256File([string] $Path, [bool] $NormalizeText) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        if ($NormalizeText) {
            $text = [IO.File]::ReadAllText($Path).TrimStart([char]0xFEFF).Replace("`r`n", "`n").TrimEnd([char]10)
            $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text))
        } else {
            $stream = [IO.File]::OpenRead($Path)
            try { $hash = $sha.ComputeHash($stream) }
            finally { $stream.Dispose() }
        }
        return ([BitConverter]::ToString($hash).Replace('-', '').ToLowerInvariant())
    } finally {
        $sha.Dispose()
    }
}

$root = [IO.Path]::GetFullPath($Site)
if (!(Test-Path -LiteralPath $root -PathType Container)) {
    throw "Site folder not found: $root"
}

$appDir = Join-Path $root 'app'
$stateDir = Join-Path $root '.apphost'
$inventoryPath = Join-Path $stateDir 'instance.json'
$settingsPath = Join-Path $root 'instance.json'
$appSettingsPath = Join-Path $appDir 'appsettings.json'
$lockPath = Join-Path $stateDir 'run.lock'
$ownerPath = Join-Path $stateDir 'run.owner.json'
$pendingPath = Join-Path $stateDir 'pending-update'
$failurePath = Join-Path $stateDir 'last-startup-failure.txt'

# Lock status
$isRunning = $false
if (Test-Path -LiteralPath $lockPath -PathType Leaf) {
    try {
        $probe = [IO.File]::Open($lockPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $probe.Dispose()
    } catch [IO.IOException] {
        $isRunning = $true
    }
}
$lockOwner = $null
if (Test-Path -LiteralPath $ownerPath -PathType Leaf) {
    try { $lockOwner = Get-Content -LiteralPath $ownerPath -Raw | ConvertFrom-Json } catch { }
}

# Build & inventory
$inventory = $null
$staleDlls = @()
$changedFiles = @()
$missingFiles = @()
if (Test-Path -LiteralPath $inventoryPath -PathType Leaf) {
    try { $inventory = Get-Content -LiteralPath $inventoryPath -Raw | ConvertFrom-Json } catch { }
    if ($inventory -and $inventory.PSObject.Properties['appFiles'] -and (Test-Path -LiteralPath $appDir -PathType Container)) {
        $known = New-Object 'Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
        foreach ($prop in $inventory.appFiles.PSObject.Properties) { [void]$known.Add($prop.Name) }
        foreach ($dll in Get-ChildItem -LiteralPath $appDir -File -Filter '*.dll' -ErrorAction SilentlyContinue) {
            if (!$known.Contains($dll.Name)) { $staleDlls += $dll.Name }
        }
        if ($VerifyHashes) {
            foreach ($prop in $inventory.appFiles.PSObject.Properties) {
                if ($prop.Name -eq 'appsettings.json') { continue }
                $filePath = Join-Path $appDir ($prop.Name.Replace('/', '\'))
                if (!(Test-Path -LiteralPath $filePath -PathType Leaf)) {
                    $missingFiles += $prop.Name
                } else {
                    $isRazor = [IO.Path]::GetExtension($filePath).Equals('.cshtml', [StringComparison]::OrdinalIgnoreCase)
                    if ((Get-Sha256File $filePath $isRazor) -ne [string]$prop.Value) {
                        $changedFiles += $prop.Name
                    }
                }
            }
        }
    }
}

# Settings & posture flags
$instanceSettings = $null
$appSettings = $null
$settingsError = $null
if (Test-Path -LiteralPath $settingsPath -PathType Leaf) {
    try { $instanceSettings = Get-Content -LiteralPath $settingsPath -Raw | ConvertFrom-Json }
    catch { $settingsError = "instance.json: $($_.Exception.Message)" }
}
if (Test-Path -LiteralPath $appSettingsPath -PathType Leaf) {
    try { $appSettings = Get-Content -LiteralPath $appSettingsPath -Raw | ConvertFrom-Json }
    catch { $settingsError = ($settingsError + " appsettings.json: $($_.Exception.Message)").Trim() }
}

$warnings = @()
if (Test-Path -LiteralPath $pendingPath -PathType Container) {
    $warnings += 'Interrupted update detected (.apphost/pending-update exists). Stop the site and re-run update-site.ps1.'
}
if (Test-Path -LiteralPath $failurePath -PathType Leaf) {
    $warnings += 'A startup failure report exists at .apphost/last-startup-failure.txt.'
}
if ($settingsError) {
    $warnings += "Invalid JSON configuration: $settingsError"
}
if ($staleDlls.Count -gt 0) {
    $warnings += "Unexpected DLL(s) in app/ not listed in .apphost/instance.json: $($staleDlls -join ', ')"
}
if ($missingFiles.Count -gt 0) {
    $warnings += "Missing shipped file(s) in app/: $(($missingFiles | Select-Object -First 5) -join ', ')"
}
if ($changedFiles.Count -gt 0) {
    $warnings += "Modified shipped file(s) in app/: $(($changedFiles | Select-Object -First 5) -join ', ')"
}

$sources = @()
if ($inventory -and $inventory.PSObject.Properties['sources'] -and $inventory.sources) {
    $sources = @($inventory.sources)
    $dirty = @($sources | Where-Object { $_.workingTreeChanges } | ForEach-Object { $_.name })
    if ($dirty.Count -gt 0) {
        $warnings += "Build contains uncommitted changes from: $($dirty -join ', ')."
    }
}

foreach ($pair in @(
    @{ Name = 'instance.json'; Obj = $instanceSettings },
    @{ Name = 'app/appsettings.json'; Obj = $appSettings }
)) {
    if (!$pair.Obj) { continue }
    if ((Get-NestedValue $pair.Obj @('BreakGlass', 'AdminPassword')) -or (Get-NestedValue $pair.Obj @('UmbracoAppHost', 'AdminPassword'))) {
        $warnings += "BreakGlass administrator password is still configured in $($pair.Name)."
    }
    if ((Get-NestedValue $pair.Obj @('BreakGlass', 'DebugSignIn')) -eq $true) {
        $warnings += "BreakGlass:DebugSignIn is set to true in $($pair.Name)."
    }
    if ((Get-NestedValue $pair.Obj @('UmbracoAppHost', 'Upgrade', 'ReportOnly')) -eq $true) {
        $warnings += "UmbracoAppHost:Upgrade:ReportOnly is enabled in $($pair.Name)."
    }
    if ((Get-NestedValue $pair.Obj @('Umbraco', 'CMS', 'Hosting', 'Debug')) -eq $true) {
        $warnings += "Umbraco:CMS:Hosting:Debug is enabled in $($pair.Name)."
    }
}

if (Get-NestedValue $instanceSettings @('Umbraco', 'CMS', 'Unattended', 'UnattendedUserPassword')) {
    $warnings += 'Initial UnattendedUserPassword is still present in instance.json (remove it once admin sign-in is verified).'
}

# Storage & backups
$sqlitePath = Join-Path $root 'data\Umbraco.sqlite.db'
$dbProvider = Get-NestedValue $instanceSettings @('ConnectionStrings', 'umbracoDbDSN_ProviderName')
$dbConnection = Get-NestedValue $instanceSettings @('ConnectionStrings', 'umbracoDbDSN')
$storage = if ($dbConnection) {
    if ($dbProvider) { "Configured ($dbProvider)" } else { 'Configured (SQL Server default)' }
} elseif (Test-Path -LiteralPath $sqlitePath -PathType Leaf) {
    "Managed SQLite ($(Format-Size (Get-Item -LiteralPath $sqlitePath).Length))"
} else {
    'Managed SQLite (not yet created)'
}

$appBackupCount = 0; [long]$appBackupBytes = 0
$appBackupsDir = Join-Path $stateDir 'backups'
if (Test-Path -LiteralPath $appBackupsDir -PathType Container) {
    $dirs = @(Get-ChildItem -LiteralPath $appBackupsDir -Directory -ErrorAction SilentlyContinue)
    $appBackupCount = $dirs.Count
    foreach ($f in Get-ChildItem -LiteralPath $appBackupsDir -Recurse -File -ErrorAction SilentlyContinue) { $appBackupBytes += $f.Length }
    if ($appBackupCount -gt 5) {
        $warnings += "$appBackupCount application backup folders ($(Format-Size $appBackupBytes)) in .apphost/backups/."
    }
}

$dbBackupCount = 0; [long]$dbBackupBytes = 0
$dbBackupsDir = Join-Path $stateDir 'database-backups'
if (Test-Path -LiteralPath $dbBackupsDir -PathType Container) {
    $files = @(Get-ChildItem -LiteralPath $dbBackupsDir -File -Filter '*.sqlite.db' -ErrorAction SilentlyContinue)
    $dbBackupCount = $files.Count
    foreach ($f in $files) { $dbBackupBytes += $f.Length }
    if ($dbBackupCount -gt 0) {
        $warnings += "$dbBackupCount unencrypted SQLite upgrade backup(s) ($(Format-Size $dbBackupBytes)) in .apphost/database-backups/."
    }
}

$coveragePath = Join-Path $stateDir 'usync-coverage.json'
if (Test-Path -LiteralPath $coveragePath -PathType Leaf) {
    try { $coverage = Get-Content -LiteralPath $coveragePath -Raw | ConvertFrom-Json } catch { $coverage = $null }
    if ($coverage -and $coverage.missing -gt 0) { $warnings += "$($coverage.missing) items have no uSync export, so an upgrade would stop. Run a full export in Settings > uSync." }
}

$freeSpaceBytes = $null
try {
    $driveRoot = [IO.Path]::GetPathRoot($root)
    if ($driveRoot) { $freeSpaceBytes = (New-Object IO.DriveInfo($driveRoot)).AvailableFreeSpace }
} catch { }

$result = [ordered]@{
    siteRoot         = $root
    running          = $isRunning
    lockOwner        = $lockOwner
    pendingUpdate    = (Test-Path -LiteralPath $pendingPath -PathType Container)
    hasStartupFailure = (Test-Path -LiteralPath $failurePath -PathType Leaf)
    build            = if ($inventory -and $inventory.PSObject.Properties['build']) { $inventory.build } else { $null }
    umbraco          = if ($inventory -and $inventory.PSObject.Properties['umbraco']) { $inventory.umbraco } else { $null }
    assembly         = if ($inventory -and $inventory.PSObject.Properties['assembly']) { $inventory.assembly } else { $null }
    sources          = $sources
    storage          = $storage
    publicUrl        = Get-NestedValue $instanceSettings @('Umbraco', 'CMS', 'WebRouting', 'UmbracoApplicationUrl')
    redirectToHttps  = Get-NestedValue $instanceSettings @('UmbracoAppHost', 'RedirectToHttps')
    appBackups       = [ordered]@{ count = $appBackupCount; bytes = $appBackupBytes }
    databaseBackups  = [ordered]@{ count = $dbBackupCount; bytes = $dbBackupBytes }
    freeSpaceBytes   = $freeSpaceBytes
    staleDlls        = $staleDlls
    missingFiles     = $missingFiles
    changedFiles     = $changedFiles
    warnings         = $warnings
}

if ($Json) {
    $result | ConvertTo-Json -Depth 10
    exit 0
}

Write-Host "AppHost Site Status: $root" -ForegroundColor Cyan
Write-Host ("  Running         : {0}" -f $(if ($isRunning) { 'YES (run.lock held)' } else { 'No (stopped)' }))
if ($isRunning -and $lockOwner) {
    Write-Host ("  Lock owner      : {0} (PID {1}, started {2})" -f $lockOwner.process, $lockOwner.pid, $lockOwner.startedUtc)
}
Write-Host ("  Build / Umbraco : {0} (Umbraco {1}, {2})" -f $(if ($result.build) { $result.build } else { '(none)' }), $(if ($result.umbraco) { $result.umbraco } else { '?' }), $(if ($result.assembly) { $result.assembly } else { '?' }))
Write-Host ("  CMS Storage     : {0}" -f $storage)
Write-Host ("  Public URL      : {0}" -f $(if ($result.publicUrl) { $result.publicUrl } else { '(not set)' }))
Write-Host ("  App Backups     : {0} folder(s), {1}" -f $appBackupCount, (Format-Size $appBackupBytes))
Write-Host ("  SQLite Backups  : {0} file(s), {1}" -f $dbBackupCount, (Format-Size $dbBackupBytes))
if ($null -ne $freeSpaceBytes) {
    Write-Host ("  Free Disk Space : {0}" -f (Format-Size $freeSpaceBytes))
}
if ($sources.Count -gt 0) {
    Write-Host "  Source Commits  :"
    foreach ($s in $sources) {
        $flag = if ($s.workingTreeChanges) { ' [UNCOMMITTED CHANGES]' } else { '' }
        Write-Host ("    - {0}: {1}{2}" -f $s.name, $s.revision, $flag)
    }
}

Write-Host ""
if ($warnings.Count -eq 0) {
    Write-Host "Posture: OK (no warnings)." -ForegroundColor Green
} else {
    Write-Host "Warnings ($($warnings.Count)):" -ForegroundColor Yellow
    foreach ($w in $warnings) { Write-Host "  - $w" -ForegroundColor Yellow }
}

if (Test-Path -LiteralPath $failurePath -PathType Leaf) {
    Write-Host ""
    Write-Host "Last startup failure (.apphost/last-startup-failure.txt):" -ForegroundColor Red
    Get-Content -LiteralPath $failurePath | ForEach-Object { Write-Host "  $_" }
}
