#Requires -Version 7.0
# Installs a build into an existing site while keeping its configuration, case data and Umbraco content.
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [string] $Site,
    [string] $Build,
    [string] $Project,
    [string] $Assembly,
    [string[]] $MsBuildProperties = @(),
    [ValidateRange(0, 100)] [int] $KeepBackups = 5,
    # Updates although the site has pages or media that an upgrade could not carry over. The new build then stops at its first start.
    [switch] $SkipExportCheck
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'deployment/SiteTools.ps1')
. (Join-Path $PSScriptRoot 'deployment/UpdateTransaction.ps1')

function Get-InstalledState([string] $SiteRoot) {
    $path = Get-SafePath $SiteRoot '.apphost/instance.json'
    if (![IO.File]::Exists($path)) { throw "Not a site created by new-site.ps1: $SiteRoot" }
    $state = Read-JsonFile $path
    if ($state.schemaVersion -notin @(2, 3)) { throw 'This site was created by different scripts and cannot be updated by this one.' }
    $app = Get-SafePath $SiteRoot app
    foreach ($entry in $state.appFiles.GetEnumerator()) {
        if ($entry.Key -eq 'appsettings.json') { continue }
        $file = Get-SafePath $app $entry.Key
        if (![IO.File]::Exists($file) -or (Get-AppFileHash $file) -ne $entry.Value) {
            throw "The installed application was changed: $($entry.Key). Make the change in the reference and publish it, or restore the file, then update again."
        }
    }
    return $state
}

function Assert-CompatibleBuild($State, $Incoming) {
    $installed = if ($State.Contains('assembly')) { $State.assembly } else { $script:ReferenceAssembly }
    if ($Incoming.assembly -ne $installed) { throw "This build runs $($Incoming.assembly) and the site runs $installed. Update it with a build of its own project." }
    if ([version]$Incoming.umbraco -lt [version]$State.umbraco) { throw 'This build runs an older Umbraco than the site. Restore a matching database backup instead of downgrading.' }
    if (([version]$Incoming.umbraco).Major -ne ([version]$State.umbraco).Major) { throw 'A major Umbraco upgrade needs its own migration plan before it is installed.' }
}

# The running site checks its working uSync folder after each start and once a day.
function Assert-CompleteExports([string] $SiteRoot) {
    $path = Get-SafePath $SiteRoot '.apphost/usync-coverage.json'
    if (![IO.File]::Exists($path)) { Write-Warning 'The installed build has not checked its uSync exports. Check Settings > Health Check > AppHost > uSync export coverage before an update.'; return }
    $coverage = Read-JsonFile $path
    if ($coverage.missing -eq 0) { return }
    throw "$($coverage.missing) items have no uSync export, so the new build would stop at its first start: $(@($coverage.examples | Select-Object -First 5) -join '; '). Start the site, run a full export in Settings > uSync, restart it and update again. -SkipExportCheck updates anyway."
}

$siteRoot = (Resolve-Path -LiteralPath $Site).Path
$statePath = Get-SafePath $siteRoot '.apphost/instance.json'
$pending = Get-SafePath $siteRoot '.apphost/pending-update'
if (![IO.File]::Exists($statePath)) { throw "Not a site created by new-site.ps1: $siteRoot" }
if ($WhatIfPreference) {
    if ([IO.Directory]::Exists($pending)) { throw 'An update was interrupted. Run update-site.ps1 without -WhatIf to recover it.' }
    $state = Get-InstalledState $siteRoot
    if (!$SkipExportCheck) { Assert-CompleteExports $siteRoot }
    if ($Build -or [IO.File]::Exists((Join-Path $PSScriptRoot build.json))) {
        $published = Resolve-Build $PSScriptRoot $Build $Project $Assembly $MsBuildProperties
        Assert-CompatibleBuild $state $published.Manifest
    }
}
if (!$PSCmdlet.ShouldProcess($siteRoot, 'Install the new application files')) { return }

$lockPath = Get-SafePath $siteRoot '.apphost/run.lock'
$ownerPath = Get-SafePath $siteRoot '.apphost/run.owner.json'
try { $running = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None) }
catch { throw 'Stop the site before updating it.' }
try {
    try { Write-JsonFile $ownerPath ([ordered]@{ pid = $PID; process = 'update-site.ps1'; machine = [Environment]::MachineName; startedUtc = [DateTimeOffset]::UtcNow.ToString('O') }) } catch { }
    Resolve-PendingUpdate $siteRoot
    $state = Get-InstalledState $siteRoot
    if (!$SkipExportCheck) { Assert-CompleteExports $siteRoot }
    $app = Get-SafePath $siteRoot app
    foreach ($path in @($state.appFiles.Keys | Where-Object { $_ -match '\.(dll|exe)$' })) {
        $probe = [IO.File]::Open((Get-SafePath $app $path), [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
        $probe.Dispose()
    }
    $published = Resolve-Build $PSScriptRoot $Build $Project $Assembly $MsBuildProperties
    $incoming = $published.Manifest
    Assert-CompatibleBuild $state $incoming
    $id = [guid]::NewGuid().ToString('N')
    $previous = if ($state.Contains('build')) { $state.build } else { $state.release }
    if ($previous -notmatch '^[\w.-]+$') { throw 'Invalid previous build name in the installed inventory.' }
    $backupName = "$previous-$id"
    $backup = Get-SafePath $siteRoot ('.apphost/backups/' + $backupName)
    $scratch = Get-SafePath $siteRoot '.apphost/preparing-update'
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
    $stage = Get-SafePath $scratch app
    try {
        Copy-Tree (Get-SafePath $published.Root app) $stage
        Assert-BuildFiles $stage $incoming.appFiles
        $settings = Get-SafePath $app 'appsettings.json'
        if ([IO.File]::Exists($settings)) { [IO.File]::Copy($settings, (Get-SafePath $stage 'appsettings.json'), $true) }
        foreach ($file in Get-ChildItem -LiteralPath $app -Recurse -Force) {
            $relative = [IO.Path]::GetRelativePath($app, $file.FullName).Replace('\', '/')
            if ($relative -like 'umbraco/Logs/*' -or $relative -like 'umbraco/Data/TEMP/*') { continue }
            $source = Get-SafePath $app $relative
            if ($file.PSIsContainer -or $relative -eq 'appsettings.json' -or $state.appFiles.Contains($relative)) { continue }
            $target = Get-SafePath $stage $relative
            if (Test-Path -LiteralPath $target) { throw "A file created in this site conflicts with a new shared file: $relative" }
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
            [IO.File]::Copy($source, $target)
        }

        $state.schemaVersion = 3
        $state.build = $incoming.id
        $state.umbraco = $incoming.umbraco
        $state.assembly = $incoming.assembly
        $state.appFiles = $incoming.appFiles
        $state.sources = @(Get-BuildSources $incoming)
        $state.updateId = $id
        $state.Remove('release')
        Write-JsonFile (Get-SafePath $scratch 'instance.json') $state
        Write-JsonFile (Get-SafePath $scratch 'plan.json') @{ id = $id; backup = $backupName; applicationOnly = $true }
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup)) | Out-Null
        # stop-point: update-staged
        [IO.Directory]::Move($scratch, $pending)
        # stop-point: journal-written
    } finally {
        if ([IO.Directory]::Exists($scratch)) { Remove-Item -LiteralPath $scratch -Recurse -Force }
    }

    # The stop-point comments mark where deployment/test-update-interruptions.ps1 stops a copy of this script.
    try {
        [IO.Directory]::Move($app, $backup)
        # stop-point: app-moved-to-backup
        [IO.Directory]::Move((Get-SafePath $pending app), $app)
        # stop-point: new-app-installed
        [IO.File]::Move((Get-SafePath $pending 'instance.json'), $statePath, $true)
        # stop-point: inventory-replaced
    } finally {
        try { Resolve-PendingUpdate $siteRoot }
        catch { throw "Keep the site stopped and rerun update-site.ps1 to finish recovery. $($_.Exception.Message)" }
    }
    Write-Host "Installed build $($incoming.id). The previous application is in $backup"
    Write-UncommittedWarning $incoming
    foreach ($helper in @('setup-iis.ps1', 'backup-site.ps1', 'site-status.ps1', 'default.htm', 'README-INSTALL.txt')) {
        $helperSource = Join-Path $PSScriptRoot ('deployment/' + $helper)
        if (Test-Path -LiteralPath $helperSource -PathType Leaf) { Copy-Item -LiteralPath $helperSource -Destination $siteRoot -Force }
    }
    if ($KeepBackups -gt 0) {
        $backupsRoot = Get-SafePath $siteRoot '.apphost/backups'
        if ([IO.Directory]::Exists($backupsRoot)) {
            $oldBackups = @(Get-ChildItem -LiteralPath $backupsRoot -Directory | Sort-Object LastWriteTimeUtc -Descending | Select-Object -Skip $KeepBackups)
            foreach ($old in $oldBackups) {
                if ($old.FullName -eq $backup) { continue }
                try { Remove-Item -LiteralPath $old.FullName -Recurse -Force }
                catch { Write-Warning "Could not remove old backup $($old.FullName): $($_.Exception.Message)" }
            }
        }
    }
    $dbBackupsDir = Get-SafePath $siteRoot '.apphost/database-backups'
    if ([IO.Directory]::Exists($dbBackupsDir)) {
        $dbBackups = @(Get-ChildItem -LiteralPath $dbBackupsDir -File -Filter '*.sqlite.db' -ErrorAction SilentlyContinue)
        if ($dbBackups.Count -gt 0) {
            Write-Warning "$($dbBackups.Count) unencrypted pre-upgrade SQLite backup(s) exist in $dbBackupsDir. Delete or archive them under your backup policy once verified."
        }
    }
    Write-Host 'Start the site to inspect the working uSync export and run any required reinstall. Keep the previous application and matching file and database backups until the site opens.'
} finally {
    try { if ([IO.File]::Exists($ownerPath)) { [IO.File]::Delete($ownerPath) } } catch { }
    $running.Dispose()
}
