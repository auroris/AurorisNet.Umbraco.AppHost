# Exercise npm resolution and the asset build without any sibling frontend or hoisted packages.
[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('^[A-Za-z][A-Za-z0-9]*$')][string] $Plugin)
$ErrorActionPreference = 'Stop'
$owner = Join-Path (Split-Path -Parent $PSScriptRoot) "plugins/$Plugin"
$workspace = (Resolve-Path -LiteralPath (Join-Path $owner 'Frontend')).Path
$scratch = [IO.Directory]::CreateTempSubdirectory("apphost-frontend-$Plugin-").FullName
$frontend = Join-Path $scratch 'Frontend'
try {
    [void][IO.Directory]::CreateDirectory($frontend)
    Get-ChildItem -LiteralPath $workspace -Force | Where-Object Name -notin 'dist','node_modules' |
        Copy-Item -Destination $frontend -Recurse
    $assets = Join-Path $owner 'src/wwwroot'
    if (Test-Path -LiteralPath $assets) {
        $target = [IO.Directory]::CreateDirectory((Join-Path $scratch 'src/wwwroot')).FullName
        Get-ChildItem -LiteralPath $assets -Force | Where-Object Name -ne 'dist' | Copy-Item -Destination $target -Recurse
    }
    Push-Location -LiteralPath $frontend
    try {
        npm ci --no-audit --no-fund
        if ($LASTEXITCODE) { throw "$Plugin npm ci failed." }
        npm run --if-present build
        if ($LASTEXITCODE) { throw "$Plugin frontend build failed." }
        npm run --if-present test
        if ($LASTEXITCODE) { throw "$Plugin frontend tests failed." }
    } finally { Pop-Location }
} finally {
    if ((Split-Path -Parent $scratch) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
