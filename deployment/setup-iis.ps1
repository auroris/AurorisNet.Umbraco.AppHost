#Requires -Version 5.1
<#
.SYNOPSIS
    Configures IIS, NTFS permissions, Windows SSO, and instance settings for an AppHost site.
.DESCRIPTION
    Windows PowerShell 5.1 compatible so it can run directly on a stock Windows Server without
    installing PowerShell 7 or cloning any Git repositories. Run from an elevated prompt.

    Every IIS setting goes into applicationHost.config. The application's web.config belongs to the build, and
    update-site.ps1 refuses to update an application whose files were changed.
.PARAMETER AppFolder
    The folder beneath -SiteRoot that holds the published application.
.PARAMETER RecycleAt
    When the application pool restarts each day, in the server's time. It replaces IIS's recycle every 29 hours.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string] $SiteRoot,
    [string] $AppFolder = 'app',
    [string] $IisSite = 'Default Web Site',
    [string] $ApplicationPath = '/',
    [string] $AppPool,
    [string] $PublicUrl,
    [ValidatePattern('^([01]?\d|2[0-3]):[0-5]\d$')] [string] $RecycleAt = '03:00',
    [switch] $SkipWindowsAuth,
    [switch] $SkipUnblock,
    [switch] $CheckOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-FullPath([string] $Path) {
    return [IO.Path]::GetFullPath($Path)
}

function Test-IsAdministrator {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Write-CheckResult([string] $Status, [string] $Area, [string] $Message) {
    $color = switch ($Status) {
        'OK'   { 'Green' }
        'WARN' { 'Yellow' }
        'FAIL' { 'Red' }
        default { 'White' }
    }
    Write-Host ("[{0,-4}] {1}: {2}" -f $Status, $Area, $Message) -ForegroundColor $color
}

# Windows PowerShell leaves $PSScriptRoot empty in a parameter's default value when it runs a script with -File.
if (!$SiteRoot) { $SiteRoot = $PSScriptRoot }
$root = Resolve-FullPath $SiteRoot
$appDir = Join-Path $root $AppFolder
if (!(Test-Path -LiteralPath $appDir -PathType Container)) {
    throw "No '$AppFolder' folder found under '$root'. Pass -SiteRoot pointing to the unzipped site folder (the parent of '$AppFolder')."
}

# The application's settings say where its data lives. A site made by new-site.ps1 keeps it beside app.
$instanceRoot = $root
$appSettingsPath = Join-Path $appDir 'appsettings.json'
if (Test-Path -LiteralPath $appSettingsPath -PathType Leaf) {
    try { $appSettings = Get-Content -LiteralPath $appSettingsPath -Raw | ConvertFrom-Json }
    catch { throw "Could not read $appSettingsPath to find the InstanceRoot. $($_.Exception.Message)" }
    if ($appSettings.PSObject.Properties['InstanceRoot'] -and $appSettings.InstanceRoot) {
        $instanceRoot = Resolve-FullPath ([IO.Path]::Combine($appDir, [string]$appSettings.InstanceRoot))
    }
}

$instanceJsonPath = Join-Path $instanceRoot 'instance.json'
if (!$AppPool) {
    if (Test-Path -LiteralPath $instanceJsonPath -PathType Leaf) {
        try {
            $parsed = Get-Content -LiteralPath $instanceJsonPath -Raw | ConvertFrom-Json
            if ($parsed.Umbraco -and $parsed.Umbraco.CMS -and $parsed.Umbraco.CMS.Hosting -and $parsed.Umbraco.CMS.Hosting.SiteName) {
                $AppPool = [string]$parsed.Umbraco.CMS.Hosting.SiteName
            }
        } catch { }
    }
    if (!$AppPool) { $AppPool = Split-Path -Leaf $root }
}

$normalizedAppPath = '/' + $ApplicationPath.Trim('/')
$failures = 0

Write-Host "AppHost IIS Setup" -ForegroundColor Cyan
Write-Host "  Site root       : $root"
Write-Host "  Physical path   : $appDir"
Write-Host "  Instance data   : $instanceRoot"
Write-Host "  IIS site / path : $IisSite$normalizedAppPath"
Write-Host "  App pool        : $AppPool"
Write-Host ""

# 1. Check .NET 10 Hosting Bundle & ASP.NET Core Module V2
$ancmCandidates = @(
    (Join-Path $env:windir 'System32\inetsrv\aspnetcorev2.dll'),
    (Join-Path $env:ProgramFiles 'IIS\Asp.Net Core Module\V2\aspnetcorev2.dll')
)
$ancm = $ancmCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if ($ancm) {
    Write-CheckResult 'OK' 'ASP.NET Core Module' "Found at $ancm"
} else {
    Write-CheckResult 'FAIL' 'ASP.NET Core Module' 'aspnetcorev2.dll not found. Install the .NET 10 Hosting Bundle.'
    $failures++
}

$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1
if ($dotnetCmd) {
    $runtimes = @(& $dotnetCmd.Source --list-runtimes 2>$null)
    $aspNet10 = @($runtimes | Where-Object { $_ -like 'Microsoft.AspNetCore.App 10.*' })
    if ($aspNet10.Count -gt 0) {
        Write-CheckResult 'OK' '.NET 10 Runtime' ($aspNet10 -join ', ')
    } else {
        Write-CheckResult 'FAIL' '.NET 10 Runtime' 'Microsoft.AspNetCore.App 10.x is not installed. Install the .NET 10 Hosting Bundle.'
        $failures++
    }
} else {
    Write-CheckResult 'FAIL' '.NET 10 Runtime' 'dotnet.exe not found on PATH. Install the .NET 10 Hosting Bundle.'
    $failures++
}

# 2. Check IIS administration library
$iisDll = Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
if (Test-Path -LiteralPath $iisDll -PathType Leaf) {
    Write-CheckResult 'OK' 'IIS' 'Microsoft.Web.Administration.dll found.'
} else {
    Write-CheckResult 'FAIL' 'IIS' 'IIS Management tools are not installed (Microsoft.Web.Administration.dll missing).'
    $failures++
}

if (!$SkipWindowsAuth) {
    if (Test-Path -LiteralPath (Join-Path $env:windir 'System32\inetsrv\authsspi.dll') -PathType Leaf) {
        Write-CheckResult 'OK' 'Windows Auth' 'The IIS Windows Authentication feature is installed.'
    } else {
        Write-CheckResult 'FAIL' 'Windows Auth' 'The IIS Windows Authentication feature is not installed. Install Web-Windows-Auth, or pass -SkipWindowsAuth for a site without Windows sign-in.'
        $failures++
    }
}
# The site starts with the pool only when this feature sends the first request.
if (Test-Path -LiteralPath (Join-Path $env:windir 'System32\inetsrv\warmup.dll') -PathType Leaf) {
    Write-CheckResult 'OK' 'Application Initialization' 'The IIS Application Initialization feature is installed.'
} else {
    Write-CheckResult 'WARN' 'Application Initialization' 'Not installed, so after a restart the site and its scheduled publishing wait for the first visitor. Install Web-AppInit.'
}

# 3. Check Mark-of-the-Web (Zone.Identifier) on extracted files
$blockedFiles = @()
try {
    $blockedFiles = @(Get-ChildItem -LiteralPath $root -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { Get-Item -LiteralPath $_.FullName -Stream 'Zone.Identifier' -ErrorAction SilentlyContinue })
} catch { }
if ($blockedFiles.Count -gt 0) {
    Write-CheckResult 'WARN' 'Blocked files' "$($blockedFiles.Count) file(s) carry Windows Mark-of-the-Web (Zone.Identifier)."
} else {
    Write-CheckResult 'OK' 'Blocked files' 'No Zone.Identifier streams found.'
}

if ($CheckOnly) {
    Write-Host ""
    if ($failures -gt 0) {
        Write-Warning "Pre-flight check found $failures blocking issue(s)."
        exit 1
    }
    Write-Host "Pre-flight check passed." -ForegroundColor Green
    exit 0
}

if ($failures -gt 0) {
    throw "Cannot continue until the $failures prerequisite failure(s) above are resolved."
}

if (!(Test-IsAdministrator)) {
    throw 'Run setup-iis.ps1 from an elevated (Administrator) PowerShell prompt.'
}

# 4. Unblock extracted files
if (!$SkipUnblock -and $blockedFiles.Count -gt 0) {
    if ($PSCmdlet.ShouldProcess($root, "Remove Zone.Identifier from $($blockedFiles.Count) file(s)")) {
        foreach ($bf in $blockedFiles) {
            Unblock-File -LiteralPath $bf.FullName -ErrorAction SilentlyContinue
        }
        Write-CheckResult 'OK' 'Unblocked' "Cleared Zone.Identifier on $($blockedFiles.Count) file(s)."
    }
}

# 5. Ensure required folders exist
$writableFolders = @(
    (Join-Path $instanceRoot 'data'),
    (Join-Path $instanceRoot 'media'),
    (Join-Path $instanceRoot 'uSync'),
    (Join-Path $instanceRoot '.apphost'),
    (Join-Path $appDir 'umbraco')
)
foreach ($folder in $writableFolders) {
    if (!(Test-Path -LiteralPath $folder -PathType Container)) {
        if ($PSCmdlet.ShouldProcess($folder, 'Create directory')) {
            [void][IO.Directory]::CreateDirectory($folder)
        }
    }
}

# 6. Configure IIS App Pool, Application, and Authentication
Add-Type -Path $iisDll
$manager = New-Object Microsoft.Web.Administration.ServerManager
try {
    $pool = $manager.ApplicationPools[$AppPool]
    if ($PSCmdlet.ShouldProcess("IIS AppPool '$AppPool'", "Create or configure: No Managed Code, LoadUserProfile=True, DisallowOverlappingRotation=True, StartMode=AlwaysRunning, no idle timeout, daily recycle at $RecycleAt")) {
        if (!$pool) { $pool = $manager.ApplicationPools.Add($AppPool) }
        $pool.ManagedRuntimeVersion = ''
        $pool.ProcessModel.LoadUserProfile = $true
        # Two workers cannot hold one instance, so the old one stops before the new one starts.
        $pool.Recycling.DisallowOverlappingRotation = $true
        # IIS stops an idle pool after 20 minutes and recycles it every 29 hours, and scheduled publishing stops with it.
        $pool['startMode'] = 'AlwaysRunning'
        $pool.ProcessModel.IdleTimeout = [TimeSpan]::Zero
        $pool.Recycling.PeriodicRestart.Time = [TimeSpan]::Zero
        $pool.Recycling.PeriodicRestart.Schedule.Clear()
        [void]$pool.Recycling.PeriodicRestart.Schedule.Add([TimeSpan]::Parse($RecycleAt))
    }

    $siteEntry = $manager.Sites[$IisSite]
    if (!$siteEntry) {
        throw "IIS site not found: '$IisSite'. Create the IIS site first (with its hostname/HTTPS binding), or pass -IisSite with an existing site name."
    }

    $existingApp = $siteEntry.Applications[$normalizedAppPath]
    if (!$existingApp) {
        if ($PSCmdlet.ShouldProcess("$IisSite$normalizedAppPath", "Create IIS application pointing to '$appDir'")) {
            $existingApp = $siteEntry.Applications.Add($normalizedAppPath, $appDir)
            $existingApp.ApplicationPoolName = $AppPool
        }
    } else {
        if ($PSCmdlet.ShouldProcess("$IisSite$normalizedAppPath", "Point IIS application to '$appDir' and assign pool '$AppPool'")) {
            $existingApp.VirtualDirectories['/'].PhysicalPath = $appDir
            $existingApp.ApplicationPoolName = $AppPool
        }
    }
    if ($PSCmdlet.ShouldProcess("$IisSite$normalizedAppPath", 'Start the application with its pool (preloadEnabled)')) {
        $existingApp['preloadEnabled'] = $true
    }

    $appLocation = $IisSite + $normalizedAppPath.TrimEnd('/')
    if ($PSCmdlet.ShouldProcess($appLocation, 'Pass application error responses through IIS')) {
        $config = $manager.GetApplicationHostConfiguration()
        $config.GetSection('system.webServer/httpErrors', $appLocation)['existingResponse'] = 'PassThrough'
    }
    if ($PSCmdlet.ShouldProcess('IIS configuration', 'Commit app pool and application changes')) {
        $manager.CommitChanges()
    }
} finally {
    $manager.Dispose()
}

# 7. Anonymous and Windows Authentication on the application, without Windows challenges under /umbraco
#
# The ASP.NET Core Module reads whether Windows Authentication is on once, for the application itself. With it off there,
# no page can sign anyone in with Windows, whatever a path beneath the application says. The embedded identity server
# challenges only at /connect/authorize; under /umbraco Umbraco owns the Authorization header, so IIS stays out of it.
if (!$SkipWindowsAuth) {
    $authPrefix = 'system.webServer/security/authentication/'
    $umbracoLocation = "$appLocation/umbraco"

    # An earlier version of this script wrote these two settings into the application's web.config, where they would
    # override the ones below.
    $webConfigPath = Join-Path $appDir 'web.config'
    if (Test-Path -LiteralPath $webConfigPath -PathType Leaf) {
        $webConfig = New-Object Xml.XmlDocument
        $webConfig.PreserveWhitespace = $true
        $webConfig.Load($webConfigPath)
        $stale = @($webConfig.SelectNodes("//security/authentication/windowsAuthentication[translate(@enabled, 'FALSE', 'false') = 'false']"))
        if ($stale.Count -gt 0) { $stale += @($webConfig.SelectNodes('//security/authentication/anonymousAuthentication[@enabled]')) }
        if ($stale.Count -gt 0 -and $PSCmdlet.ShouldProcess($webConfigPath, 'Remove authentication settings, which belong in applicationHost.config')) {
            foreach ($element in $stale) {
                $element.RemoveAttribute('enabled')
                # An element this leaves empty goes too, so the file holds what the build shipped.
                while ($element -and !@($element.SelectNodes('*')).Count -and $element.LocalName -in @('anonymousAuthentication', 'windowsAuthentication', 'authentication', 'security', 'system.webServer')) {
                    $parent = $element.ParentNode
                    [void]$parent.RemoveChild($element)
                    $element = $parent
                }
            }
            $webConfig.Save($webConfigPath)
            Write-CheckResult 'WARN' 'web.config' 'Removed authentication settings that override IIS. If update-site.ps1 reports that web.config was changed, copy web.config from the installed build over it.'
        }
    }

    $manager = New-Object Microsoft.Web.Administration.ServerManager
    try {
        if ($PSCmdlet.ShouldProcess($appLocation, 'Enable Anonymous and Windows Authentication, and turn Windows challenges off under /umbraco')) {
            $config = $manager.GetApplicationHostConfiguration()
            foreach ($location in @($appLocation, $umbracoLocation)) {
                $config.GetSection($authPrefix + 'anonymousAuthentication', $location)['enabled'] = $true
                $config.GetSection($authPrefix + 'windowsAuthentication', $location)['enabled'] = $location -eq $appLocation
            }
            # A path with settings of its own must keep the application's handler, or IIS can answer it with StaticFile
            # and return 404 before ASP.NET Core sees the request.
            $source = @($manager.GetWebConfiguration($IisSite, $normalizedAppPath).GetSection('system.webServer/handlers').GetCollection() | Where-Object { $_['name'] -eq 'aspNetCore' })
            if ($source.Count -eq 1 -and $source[0]['modules'] -eq 'AspNetCoreModuleV2') {
                $handlers = $config.GetSection('system.webServer/handlers', $umbracoLocation).GetCollection()
                $target = @($handlers | Where-Object { $_['name'] -eq 'aspNetCore' })
                $mapping = if ($target.Count) { $target[0] } else { $handlers.CreateElement('add') }
                foreach ($attribute in @('name', 'path', 'verb', 'modules', 'resourceType', 'requireAccess', 'preCondition')) {
                    $mapping[$attribute] = $source[0][$attribute]
                }
                if (!$target.Count) { [void]$handlers.AddAt(0, $mapping) }
            }
            $manager.CommitChanges()
            Write-CheckResult 'OK' 'IIS Authentication' "Enabled Anonymous and Windows Authentication on $appLocation, without Windows challenges under /umbraco."
        }
    } finally {
        $manager.Dispose()
    }
}

# 8. Apply least-privilege NTFS permissions for IIS AppPool\<AppPool>
function Invoke-Icacls([string] $Target, [string] $Grant) {
    $output = @(& icacls $Target /grant $Grant /Q 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw "icacls failed for '$Target' (exit $LASTEXITCODE): $($output -join ' ')"
    }
}

$identity = "IIS AppPool\$AppPool"
if ($PSCmdlet.ShouldProcess($appDir, "Grant ReadAndExecute to '$identity'")) {
    Invoke-Icacls $appDir "${identity}:(OI)(CI)RX"
}
foreach ($folder in $writableFolders) {
    if ($PSCmdlet.ShouldProcess($folder, "Grant Modify to '$identity'")) {
        Invoke-Icacls $folder "${identity}:(OI)(CI)M"
    }
}
# The identity server limits each key file to this account itself, which Modify does not allow for files that somebody else put
# there, as a restore does.
$keysFolder = Join-Path $instanceRoot 'data\keys'
if ((Test-Path -LiteralPath $keysFolder -PathType Container) -and $PSCmdlet.ShouldProcess($keysFolder, "Grant Full control to '$identity'")) {
    Invoke-Icacls $keysFolder "${identity}:(OI)(CI)F"
}
if (Test-Path -LiteralPath $instanceJsonPath -PathType Leaf) {
    if ($PSCmdlet.ShouldProcess($instanceJsonPath, "Grant Read to '$identity'")) {
        Invoke-Icacls $instanceJsonPath "${identity}:R"
    }
} else {
    if ($PSCmdlet.ShouldProcess($instanceRoot, "Grant Modify (this folder only) to '$identity' so first start can create instance.json")) {
        Invoke-Icacls $instanceRoot "${identity}:M"
    }
}
Write-CheckResult 'OK' 'Permissions' "Applied NTFS permissions for $identity."

# 9. Update UmbracoApplicationUrl in instance.json if -PublicUrl was supplied
if ($PublicUrl) {
    $trimmedUrl = $PublicUrl.TrimEnd('/') + '/'
    if (Test-Path -LiteralPath $instanceJsonPath -PathType Leaf) {
        if ($PSCmdlet.ShouldProcess($instanceJsonPath, "Set Umbraco:CMS:WebRouting:UmbracoApplicationUrl = '$trimmedUrl'")) {
            $json = Get-Content -LiteralPath $instanceJsonPath -Raw | ConvertFrom-Json
            if (!($json.PSObject.Properties['Umbraco'])) {
                $json | Add-Member -NotePropertyName 'Umbraco' -NotePropertyValue (New-Object PSObject)
            }
            if (!($json.Umbraco.PSObject.Properties['CMS'])) {
                $json.Umbraco | Add-Member -NotePropertyName 'CMS' -NotePropertyValue (New-Object PSObject)
            }
            if (!($json.Umbraco.CMS.PSObject.Properties['WebRouting'])) {
                $json.Umbraco.CMS | Add-Member -NotePropertyName 'WebRouting' -NotePropertyValue (New-Object PSObject)
            }
            if ($json.Umbraco.CMS.WebRouting.PSObject.Properties['UmbracoApplicationUrl']) {
                $json.Umbraco.CMS.WebRouting.UmbracoApplicationUrl = $trimmedUrl
            } else {
                $json.Umbraco.CMS.WebRouting | Add-Member -NotePropertyName 'UmbracoApplicationUrl' -NotePropertyValue $trimmedUrl
            }
            $utf8NoBom = New-Object Text.UTF8Encoding($false)
            [IO.File]::WriteAllText($instanceJsonPath, ($json | ConvertTo-Json -Depth 100), $utf8NoBom)
            Write-CheckResult 'OK' 'instance.json' "Set UmbracoApplicationUrl to $trimmedUrl"
        }
    } else {
        Write-CheckResult 'WARN' 'instance.json' "instance.json does not exist yet; after first start set Umbraco:CMS:WebRouting:UmbracoApplicationUrl to $trimmedUrl."
    }
} elseif ($normalizedAppPath -ne '/') {
    Write-CheckResult 'WARN' 'Sub-path URL' "Mounted at '$normalizedAppPath'. Pass -PublicUrl 'https://<hostname>$normalizedAppPath/' or set Umbraco:CMS:WebRouting:UmbracoApplicationUrl in instance.json."
}

Write-Host ""
Write-Host "Setup complete." -ForegroundColor Green
Write-Host "  1. Browse to the site to verify startup (first boot installs Umbraco automatically)."
Write-Host "  2. For initial backoffice sign-in at /umbraco, read UnattendedUserEmail and UnattendedUserPassword in:"
Write-Host "     $instanceJsonPath"
Write-Host "  3. Run .\site-status.ps1 at any time to inspect site health, version, locks and backups."
