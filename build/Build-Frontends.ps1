$ErrorActionPreference = 'Stop'
$plugins = Join-Path $PSScriptRoot '../plugins'
foreach ($plugin in 'ApplicationTheme','Authentication','WebsiteTheme') {
    $frontend = Join-Path $plugins "$plugin/Frontend"
    & npm --prefix $frontend ci --no-audit --no-fund
    if ($LASTEXITCODE) { throw "Could not restore the $plugin frontend." }
    & npm --prefix $frontend run build
    if ($LASTEXITCODE) { throw "Could not build the $plugin frontend." }
}
