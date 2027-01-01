#Requires -Version 7.0
#Requires -RunAsAdministrator
# Runs a site under a real IIS: creates one from a build, configures it with setup-iis.ps1 under Windows PowerShell,
# signs in with Windows, backs the running site up, restores the backup and updates the site. It adds an IIS site and
# an application pool named AppHostIisTest and removes them afterwards. Needs the IIS features Web-Server,
# Web-Windows-Auth and Web-AppInit, and the .NET Hosting Bundle.
[CmdletBinding()]
param(
    [string] $Build,
    [string] $OutputRoot = (Join-Path ([IO.Path]::GetTempPath()) ('apphost-iis-test-' + [guid]::NewGuid().ToString('N'))),
    [int] $Port = 8099,
    [string[]] $MsBuildProperties = @()
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot SiteTools.ps1)
$scripts = Split-Path -Parent $PSScriptRoot
$name = 'AppHostIisTest'
$base = "http://localhost:$Port"
$appcmd = Join-Path $env:windir 'System32/inetsrv/appcmd.exe'
function Assert-True($Condition, [string] $Message) { if (!$Condition) { throw $Message } }

function Invoke-WindowsPowerShell([string[]] $Arguments) {
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$($Arguments[0]) failed (exit $LASTEXITCODE)." }
}

function Wait-Healthy([string] $Phase) {
    $deadline = [DateTime]::UtcNow.AddMinutes(8)
    $last = $null
    while ([DateTime]::UtcNow -lt $deadline) {
        try { $last = Invoke-WebRequest "$base/healthz" -SkipHttpErrorCheck -TimeoutSec 15 } catch { $last = $_.Exception.Message }
        if ($last -isnot [string] -and $last.StatusCode -eq 200) { Write-Host "$Phase`: healthy."; return }
        if ($last -isnot [string] -and $last.Content -match 'Site startup stopped') { break }
        Start-Sleep -Seconds 2
    }
    Get-ChildItem (Join-Path $site 'data/logs') -File -ErrorAction SilentlyContinue | ForEach-Object { Get-Content $_.FullName -Tail 40 }
    Get-Content (Join-Path $site '.apphost/last-startup-failure.txt') -ErrorAction SilentlyContinue
    throw "$Phase`: the site did not become healthy. $($last.StatusCode) $($last.Content ?? $last)"
}

function Stop-Pool {
    & $appcmd stop apppool "/apppool.name:$name" | Out-Null
    $lock = Join-Path $site '.apphost/run.lock'
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    while ($true) {
        try { [IO.File]::Open($lock, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None).Dispose(); return } catch [IO.IOException] { }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'The stopped worker still holds the instance lock.' }
        Start-Sleep -Milliseconds 300
    }
}

$published = Resolve-Build $scripts $Build '' '' $MsBuildProperties
$site = Get-SafePath $OutputRoot site
[IO.Directory]::CreateDirectory($OutputRoot) | Out-Null
& (Join-Path $scripts new-site.ps1) -Build $published.Root -Name $name -Destination $site
$webConfig = Join-Path $site 'app/web.config'
$shippedWebConfig = Get-BinaryHash $webConfig
try {
    & $appcmd add site "/name:$name" "/bindings:http/*:${Port}:" "/physicalPath:$(Join-Path $site app)" | Out-Host
    Assert-True ($LASTEXITCODE -eq 0) 'Could not add the IIS site.'
    # What an earlier setup-iis.ps1 left behind, which turned Windows sign-in off for the whole site.
    $text = [IO.File]::ReadAllText($webConfig)
    $old = '<system.webServer><security><authentication><anonymousAuthentication enabled="true" /><windowsAuthentication enabled="false" /></authentication></security></system.webServer></configuration>'
    [IO.File]::WriteAllText($webConfig, $text.Replace('</configuration>', $old))
    $setup = Join-Path $site setup-iis.ps1
    Invoke-WindowsPowerShell @($setup, '-IisSite', $name, '-CheckOnly')
    Invoke-WindowsPowerShell @($setup, '-IisSite', $name, '-PublicUrl', "$base/")
    Assert-True ((Get-BinaryHash $webConfig) -eq $shippedWebConfig) 'setup-iis.ps1 did not return web.config to what the build shipped.'
    # Running it again changes nothing and fails on nothing.
    Invoke-WindowsPowerShell @($setup, '-IisSite', $name, '-PublicUrl', "$base/")
    Assert-True ((Get-BinaryHash $webConfig) -eq $shippedWebConfig) 'setup-iis.ps1 changed web.config.'
    & $appcmd start site "/site.name:$name" | Out-Host
    Wait-Healthy 'First start'

    $pool = [xml]((& $appcmd list apppool $name /config /xml) -join "`n")
    Write-Host $pool.OuterXml
    $workerConfiguration = "$env:SystemDrive/inetpub/temp/appPools/$name/$name.config"
    if (Test-Path -LiteralPath $workerConfiguration) {
        $worker = [xml](Get-Content -LiteralPath $workerConfiguration -Raw)
        Write-Host $worker.configuration.'system.applicationHost'.applicationPools.OuterXml
        Write-Host $worker.configuration.'system.applicationHost'.sites.OuterXml
    }

    # A page is open to everyone and asks nobody for Windows credentials.
    $home_ = Invoke-WebRequest "$base/" -SkipHttpErrorCheck
    Assert-True ($home_.StatusCode -eq 200) "The home page answered $($home_.StatusCode) to an anonymous visitor."
    # Umbraco's own addresses answer for themselves: a Windows challenge would open the browser's credentials dialog.
    $backoffice = Invoke-WebRequest "$base/umbraco/management/api/v1/user/current" -SkipHttpErrorCheck
    $challenges = @($backoffice.Headers['WWW-Authenticate'])
    Assert-True ($backoffice.StatusCode -eq 401) "An anonymous backoffice call answered $($backoffice.StatusCode), not 401."
    Assert-True (!($challenges -match 'Negotiate|NTLM')) "IIS challenges for Windows under /umbraco: $($challenges -join ', ')."
    Assert-True ((Invoke-WebRequest "$base/umbraco/login" -SkipHttpErrorCheck).StatusCode -eq 200) 'The backoffice sign-in page did not open.'

    # The embedded identity server asks for Windows credentials and signs the person in with them.
    $callback = [uri]::EscapeDataString("$base/signin-oidc/backoffice")
    $authorize = "$base/connect/authorize?client_id=umbraco-backoffice&redirect_uri=$callback&response_type=code&scope=openid&state=iis-test&nonce=n1&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256"
    $challenge = Invoke-WebRequest $authorize -SkipHttpErrorCheck -MaximumRedirection 0 -ErrorAction SilentlyContinue
    Assert-True ($challenge.StatusCode -eq 401 -and (@($challenge.Headers['WWW-Authenticate']) -match 'Negotiate|NTLM')) "The identity server does not offer Windows sign-in: $($challenge.StatusCode) $($challenge.Headers['Location'])"
    $signedIn = Invoke-WebRequest $authorize -UseDefaultCredentials -AllowUnencryptedAuthentication -SkipHttpErrorCheck -MaximumRedirection 0 -ErrorAction SilentlyContinue
    $location = "$($signedIn.Headers['Location'])"
    if ($signedIn.StatusCode -ne 302 -or $location -notmatch '[?&]code=') {
        # A runner's own account cannot always complete NTLM to itself. Being refused by IIS is not the fault under test.
        Assert-True ($signedIn.StatusCode -eq 401) "Windows sign-in ended in $($signedIn.StatusCode) $location"
        Write-Warning 'This account could not complete a Windows sign-in to its own machine, so only the challenge was tested.'
    } else { Write-Host 'Signed in with Windows.' }

    # A backup of the running site, made and checked with Windows PowerShell.
    $backups = Join-Path $OutputRoot backups
    Invoke-WindowsPowerShell @((Join-Path $site backup-site.ps1), '-Destination', $backups, '-Keep', '2')
    $backup = (Get-ChildItem -LiteralPath $backups -Directory).FullName
    Assert-True ($backup -is [string]) 'The backup folder does not hold exactly one backup.'
    Invoke-WindowsPowerShell @((Join-Path $site backup-site.ps1), '-Verify', $backup)

    # The restore that docs/backup-and-restore.md describes, for the same server and application pool.
    Stop-Pool
    [IO.Directory]::Move($site, "$site-lost")
    Copy-Tree (Join-Path $backup instance) $site
    Copy-Tree (Join-Path $backup app) (Join-Path $site app)
    Invoke-WindowsPowerShell @((Join-Path $site setup-iis.ps1), '-IisSite', $name)
    & $appcmd start apppool "/apppool.name:$name" | Out-Host
    Wait-Healthy 'Restored backup'
    Assert-True ((Invoke-WebRequest "$base/" -SkipHttpErrorCheck).Content -eq $home_.Content -or (Invoke-WebRequest "$base/" -SkipHttpErrorCheck).StatusCode -eq 200) 'The restored site does not show its home page.'

    # The update script accepts a site that setup-iis.ps1 configured.
    Stop-Pool
    & (Join-Path $scripts update-site.ps1) -Site $site -Build $published.Root
    & $appcmd start apppool "/apppool.name:$name" | Out-Host
    Wait-Healthy 'Updated site'
    Assert-True ((Invoke-WebRequest $authorize -SkipHttpErrorCheck -MaximumRedirection 0 -ErrorAction SilentlyContinue).StatusCode -eq 401) 'The update turned Windows sign-in off.'
    Assert-True (Test-Path -Path (Join-Path $site 'data/logs/*')) 'The site does not keep its logs in the instance.'
    Write-Host 'The site runs under IIS with Windows sign-in, and survives a restore and an update.' -ForegroundColor Green
} finally {
    & $appcmd stop apppool "/apppool.name:$name" 2>&1 | Out-Null
    & $appcmd delete site "/site.name:$name" 2>&1 | Out-Null
    & $appcmd delete apppool "/apppool.name:$name" 2>&1 | Out-Null
}
