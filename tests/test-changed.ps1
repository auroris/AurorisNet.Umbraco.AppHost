[CmdletBinding()]
param(
    [string] $Base = 'origin/main',
    [int] $Shards = 3,
    [switch] $Site,
    [switch] $List,
    [switch] $ListFrontend,
    [switch] $ListBuild,
    [switch] $All
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$allProjects = @(Get-ChildItem "$repo/tests/*/*Tests.csproj","$repo/plugins/*/tests/*Tests.csproj" -File -ErrorAction SilentlyContinue |
    ForEach-Object { [IO.Path]::GetRelativePath($repo, $_.FullName).Replace('\', '/') })
$allFrontends = @(Get-ChildItem "$repo/plugins/*/Frontend/package.json" -File -ErrorAction SilentlyContinue |
    ForEach-Object { $_.Directory.Parent.Name })
$pluginProjects = @{}
foreach ($file in Get-ChildItem "$repo/plugins/*/src/AppHost.*.csproj" -File) {
    $pluginProjects[$file.Directory.Parent.Name] = [IO.Path]::GetRelativePath($repo, $file.FullName).Replace('\', '/')
}
$owners = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$projects = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$full = $All.IsPresent
$siteProject = 'tests/UmbracoAppHost.Tests/UmbracoAppHost.Tests.csproj'

if (!$full) {
    try {
        # --no-renames returns both paths of a rename. Include staged, unstaged and untracked work.
        $changed = @(git -C $repo -c core.quotepath=false diff --name-only --no-renames "$Base...HEAD" --)
        if ($LASTEXITCODE) { throw "Cannot compare $Base with HEAD." }
        $changed += @(git -C $repo -c core.quotepath=false diff --name-only --no-renames HEAD --)
        if ($LASTEXITCODE) { throw 'Cannot read the working changes.' }
        $changed += @(git -C $repo -c core.quotepath=false ls-files --others --exclude-standard)
        if ($LASTEXITCODE) { throw 'Cannot list untracked files.' }
        foreach ($path in $changed | Sort-Object -Unique) {
            if ($path -match '^plugins/([^/]+)/' -or $path -match '^Migrations/[^/]+-(?:Base|Current|[0-9][^/]*)/([^/]+)/') {
                $owner = $Matches[1]
                if (!$pluginProjects.ContainsKey($owner)) { $full = $true; break }
                [void]$owners.Add($owner)
                if ($Site) { [void]$projects.Add($siteProject) }
            } elseif ($path -like 'tests/ThemeTesting/*') {
                [void]$owners.Add('WebsiteTheme')
                [void]$owners.Add('ApplicationTheme')
            } elseif ($path -match '^(tests/[^/]*Tests)/') {
                foreach ($project in $allProjects -like "$($Matches[1])/*") { [void]$projects.Add($project) }
            } elseif ($path -match '(^docs/|\.md$)') {
                continue
            } else { $full = $true; break }
        }
    } catch { Write-Warning "$($_.Exception.Message) Selecting all checks."; $full = $true }
}
if ($full) {
    $selected = $allProjects
    $frontends = $allFrontends
    $buildOwners = $pluginProjects.Keys
} else {
    foreach ($owner in $owners) {
        foreach ($project in $allProjects -like "plugins/$owner/tests/*") { [void]$projects.Add($project) }
    }
    $selected = @($projects | Sort-Object)
    $frontends = @($allFrontends | Where-Object { $owners.Contains($_) })
    $buildOwners = $owners
}
$builds = @(foreach ($owner in $buildOwners | Sort-Object) {
    if (!($allProjects -like "plugins/$owner/tests/*")) { $pluginProjects[$owner] }
})
if ($ListBuild) { $builds; return }
if ($ListFrontend) { $frontends; return }
if ($List) { $selected; return }
Push-Location -LiteralPath $repo
try {
    foreach ($project in $builds) {
        dotnet build $project --nologo -v quiet
        if ($LASTEXITCODE) { throw "Could not build $project." }
    }
    foreach ($owner in $frontends) { & "$PSScriptRoot/test-frontend.ps1" -Plugin $owner }
    if ($selected) { & "$PSScriptRoot/test-parallel.ps1" -Project $selected -Shards $Shards }
} finally { Pop-Location }
