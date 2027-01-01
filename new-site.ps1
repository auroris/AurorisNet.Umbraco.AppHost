#Requires -Version 7.0
# Creates an independent site from the reference: publishes the application (or reuses a build with
# -Build), copies it and generates the site's identity and credentials. On first start the host
# selects the registered plugins, seeds the working uSync folder and installs Umbraco.
# -Project publishes another host that references the library instead of the reference launcher.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z_][A-Za-z0-9_-]*$')] [string] $Name,
    [string] $Destination = (Join-Path (Get-Location) $Name),
    [string] $Build,
    [string] $Project,
    [string] $Assembly,
    [string[]] $MsBuildProperties = @()
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'deployment/SiteTools.ps1')
$siteRoot = [IO.Path]::GetFullPath($Destination)
if (Test-Path -LiteralPath $siteRoot) { throw "Destination already exists: $siteRoot" }
$published = Resolve-Build $PSScriptRoot $Build $Project $Assembly $MsBuildProperties
$stage = Get-SafePath ([IO.Path]::GetDirectoryName($siteRoot)) ('.apphost-new-' + [guid]::NewGuid().ToString('N'))
try {
    Copy-Tree (Join-Path $published.Root app) (Get-SafePath $stage app)
    Assert-BuildFiles (Get-SafePath $stage app) $published.Manifest.appFiles
    # The published settings point at the reference checkout; a site's data lives beside its app folder.
    $appSettingsPath = Get-SafePath $stage 'app/appsettings.json'
    $appSettings = Read-JsonFile $appSettingsPath
    $appSettings.InstanceRoot = '..'
    Write-JsonFile $appSettingsPath $appSettings
    New-InstanceSettings $stage $Name
    $export = Get-SafePath $stage 'app/uSync'
    $working = Get-SafePath $stage uSync
    [void][IO.Directory]::CreateDirectory($working)
    # Current hosts determine the enabled foundation when the composers run. A preseeded
    # inactive plugin item would look like a site export during first boot.
    if (!$published.Manifest.embeddedFoundation -and !(Get-ChildItem -LiteralPath $export -File -Filter '.apphost-*.files' | Select-Object -First 1)) {
        $null = Copy-SyncDefinitions $export $working -IncludeContent
    }
    Write-JsonFile (Get-SafePath $stage '.apphost/instance.json') ([ordered]@{
        schemaVersion = 3; name = $Name; build = $published.Manifest.id; umbraco = $published.Manifest.umbraco
        assembly = $published.Manifest.assembly
        # The commits the build was made from, so the site says what it runs after the build folder is gone.
        sources = @(Get-BuildSources $published.Manifest)
        appFiles = $published.Manifest.appFiles
    })
    foreach ($helper in @('start-site.ps1', 'setup-iis.ps1', 'backup-site.ps1', 'site-status.ps1', 'default.htm', 'README-INSTALL.txt')) {
        $helperSource = Join-Path $PSScriptRoot ('deployment/' + $helper)
        if (Test-Path -LiteralPath $helperSource -PathType Leaf) { Copy-Item -LiteralPath $helperSource -Destination $stage }
    }
    [IO.Directory]::Move($stage, $siteRoot)
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
Write-UncommittedWarning $published.Manifest
Write-Host "Created $siteRoot from build $($published.Manifest.id)."
Write-Host "Start locally with: pwsh '$siteRoot/start-site.ps1', or configure IIS with: powershell -ExecutionPolicy Bypass -File '$siteRoot/setup-iis.ps1'."
Write-Host "Administrator credentials: $siteRoot/instance.json"
