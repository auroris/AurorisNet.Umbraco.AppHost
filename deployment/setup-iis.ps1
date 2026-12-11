#Requires -Version 5.1
<#
.SYNOPSIS
    Configures IIS, NTFS permissions, Windows SSO, and instance settings for an AppHost site.
.DESCRIPTION
    Windows PowerShell 5.1 compatible so it can run directly on a stock Windows Server without
    installing PowerShell 7 or cloning any Git repositories. Run from an elevated prompt.
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string] $SiteRoot = $PSScriptRoot,
    [string] $IisSite = 'Default Web Site',
    [string] $ApplicationPath = '/',
    [string] $AppPool,
    [string] $PublicUrl,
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

$root = Resolve-FullPath $SiteRoot
$appDir = Join-Path $root 'app'
if (!(Test-Path -LiteralPath $appDir -PathType Container)) {
    throw "No 'app' folder found under '$root'. Pass -SiteRoot pointing to the unzipped site folder (the parent of 'app')."
}

$instanceJsonPath = Join-Path $root 'instance.json'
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
    (Join-Path $root 'data'),
    (Join-Path $root 'media'),
    (Join-Path $root 'uSync'),
    (Join-Path $root '.apphost'),
    (Join-Path $appDir 'umbraco'),
    (Join-Path $appDir 'Views')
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
    if (!$pool) {
        if ($PSCmdlet.ShouldProcess("IIS AppPool '$AppPool'", 'Create application pool (No Managed Code, LoadUserProfile=True, DisallowOverlappingRotation=True)')) {
            $pool = $manager.ApplicationPools.Add($AppPool)
            $pool.ManagedRuntimeVersion = ''
            $pool.ProcessModel.LoadUserProfile = $true
            $pool.Recycling.DisallowOverlappingRotation = $true
        }
    } else {
        if ($PSCmdlet.ShouldProcess("IIS AppPool '$AppPool'", 'Configure No Managed Code, LoadUserProfile=True, DisallowOverlappingRotation=True')) {
            $pool.ManagedRuntimeVersion = ''
            $pool.ProcessModel.LoadUserProfile = $true
            $pool.Recycling.DisallowOverlappingRotation = $true
        }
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

# 7. Configure Anonymous Auth at app root and scope Windows Auth exclusively to /connect/authorize
if (!$SkipWindowsAuth) {
    $manager = New-Object Microsoft.Web.Administration.ServerManager
    try {
        $web = $manager.GetWebConfiguration($IisSite, $normalizedAppPath)
        $authPrefix = 'system.webServer/security/authentication/'
        $anonSection = $web.GetSection($authPrefix + 'anonymousAuthentication')
        $winSection = $web.GetSection($authPrefix + 'windowsAuthentication')
        if (!$winSection) {
            Write-CheckResult 'WARN' 'Windows Auth' 'IIS Windows Authentication feature is not installed. Re-run with -SkipWindowsAuth or install Web-Windows-Auth.'
        } else {
            $appLocationPrefix = $IisSite + $normalizedAppPath.TrimEnd('/')
            $umbracoLocation = "$appLocationPrefix/umbraco"
            $ssoLocation = "$appLocationPrefix/connect/authorize"
            if ($PSCmdlet.ShouldProcess($ssoLocation, 'Enable Anonymous Auth on app, disable Windows Auth at app root and /umbraco, and enable Windows Auth only on /connect/authorize')) {
                $anonSection['enabled'] = $true
                $winSection['enabled'] = $false
                $config = $manager.GetApplicationHostConfiguration()
                $config.GetSection($authPrefix + 'anonymousAuthentication', $umbracoLocation)['enabled'] = $true
                $config.GetSection($authPrefix + 'windowsAuthentication', $umbracoLocation)['enabled'] = $false
                $config.GetSection($authPrefix + 'anonymousAuthentication', $ssoLocation)['enabled'] = $true
                $config.GetSection($authPrefix + 'windowsAuthentication', $ssoLocation)['enabled'] = $true

                $source = @($web.GetSection('system.webServer/handlers').GetCollection() | Where-Object { $_['name'] -eq 'aspNetCore' })
                if ($source.Count -eq 1 -and $source[0]['modules'] -eq 'AspNetCoreModuleV2') {
                    foreach ($childLocation in @($umbracoLocation, $ssoLocation)) {
                        $handlers = $config.GetSection('system.webServer/handlers', $childLocation).GetCollection()
                        $target = @($handlers | Where-Object { $_['name'] -eq 'aspNetCore' })
                        $mapping = if ($target.Count) { $target[0] } else { $handlers.CreateElement('add') }
                        foreach ($attribute in @('name', 'path', 'verb', 'modules', 'resourceType', 'requireAccess', 'preCondition')) {
                            $mapping[$attribute] = $source[0][$attribute]
                        }
                        if (!$target.Count) { [void]$handlers.AddAt(0, $mapping) }
                    }
                }
                $manager.CommitChanges()
                Write-CheckResult 'OK' 'IIS Authentication' "Configured Anonymous Auth on $IisSite$normalizedAppPath and scoped Windows SSO to $ssoLocation."
            }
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
if (Test-Path -LiteralPath $instanceJsonPath -PathType Leaf) {
    if ($PSCmdlet.ShouldProcess($instanceJsonPath, "Grant Read to '$identity'")) {
        Invoke-Icacls $instanceJsonPath "${identity}:R"
    }
} else {
    if ($PSCmdlet.ShouldProcess($root, "Grant Modify (this folder only) to '$identity' so first start can create instance.json")) {
        Invoke-Icacls $root "${identity}:M"
    }
}
Write-CheckResult 'OK' 'Permissions' "Applied NTFS permissions for $identity."

# 9. Update UmbracoApplicationUrl in instance.json if -PublicUrl was supplied
if ($PublicUrl) {
    $trimmedUrl = $PublicUrl.TrimEnd('/') + '/'
    if (Test-Path -LiteralPath $instanceJsonPath -PathType Leaf) {
        if ($PSCmdlet.ShouldProcess($instanceJsonPath, "Set Umbraco:CMS:WebRouting:UmbracoApplicationUrl = '$trimmedUrl'")) {
            $json = Get-Content -LiteralPath $instanceJsonPath -Raw | ConvertFrom-Json
            if (!($json.PSObject.Properties.Name -contains 'Umbraco')) {
                $json | Add-Member -NotePropertyName 'Umbraco' -NotePropertyValue (New-Object PSObject)
            }
            if (!($json.Umbraco.PSObject.Properties.Name -contains 'CMS')) {
                $json.Umbraco | Add-Member -NotePropertyName 'CMS' -NotePropertyValue (New-Object PSObject)
            }
            if (!($json.Umbraco.CMS.PSObject.Properties.Name -contains 'WebRouting')) {
                $json.Umbraco.CMS | Add-Member -NotePropertyName 'WebRouting' -NotePropertyValue (New-Object PSObject)
            }
            if ($json.Umbraco.CMS.WebRouting.PSObject.Properties.Name -contains 'UmbracoApplicationUrl') {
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
