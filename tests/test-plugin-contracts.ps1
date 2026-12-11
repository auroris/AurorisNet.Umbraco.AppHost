# Check the project graph and the literal view and web asset paths resolved at run time.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$pluginRoot = Join-Path $repo 'plugins'
$projects = Get-ChildItem "$pluginRoot/*/src/*Plugin.cs" -File
$viewOwners = @{}
$views = @()
$assets = @{}
$assetSources = @()
function Register-Asset([string] $url, [string] $owner) {
    if ($assets.ContainsKey($url)) { throw "$owner and $($assets[$url]) both publish $url." }
    $assets[$url] = $owner
}
function Register-WebRootAssets([string] $webRoot, $content, [string] $owner) {
    foreach ($file in $content) {
        $path = [IO.Path]::GetRelativePath($webRoot, $file.FullPath).Replace('\','/')
        if ($path.StartsWith('../') -or [IO.Path]::IsPathRooted($path)) { continue }
        Register-Asset ('/' + $path) $owner
        if ($file.Extension -in '.js','.mjs','.css','.html','.json') {
            [pscustomobject]@{ Owner=$owner; File=$file.FullPath }
        }
    }
}
$core = Get-Item -LiteralPath (Join-Path $repo 'src/UmbracoAppHost/UmbracoAppHost.csproj')
$coreItems = dotnet msbuild $core.FullName -nologo -getItem:Content
if ($LASTEXITCODE) { throw "Could not evaluate $($core.FullName)." }
$coreContent = ($coreItems -join [Environment]::NewLine | ConvertFrom-Json).Items.Content
$assetSources += @(Register-WebRootAssets (Join-Path $core.DirectoryName 'wwwroot') $coreContent $core.BaseName)
foreach ($project in $projects) {
    $owner = $project.Directory.Parent.Name
    $frontend = Join-Path $project.Directory.Parent.FullName 'Frontend'
    $webRoot = Join-Path $project.DirectoryName 'wwwroot'
    $assetSources += @(Register-WebRootAssets $webRoot $coreContent $owner)
    if (Test-Path -LiteralPath $frontend) {
        foreach ($file in Get-ChildItem (Join-Path $frontend 'dist') -File -Recurse | Where-Object Name -ne '.build-stamp') {
            Register-Asset ('/' + [IO.Path]::GetRelativePath($frontend, $file.FullName).Replace('\','/')) $owner
        }
        $assetSources += @(Get-ChildItem (Join-Path $frontend 'src') -File -Recurse | ForEach-Object { [pscustomobject]@{ Owner=$owner; File=$_.FullName } })
    }
    $assetSources += @(Get-ChildItem -LiteralPath $project.DirectoryName -File -Filter '*.cs' | ForEach-Object { [pscustomobject]@{ Owner=$owner; File=$_.FullName } })
    $root = Join-Path $project.DirectoryName 'Views'
    if (!(Test-Path -LiteralPath $root)) { continue }
    foreach ($file in Get-ChildItem -LiteralPath $root -Filter '*.cshtml' -File -Recurse) {
        $name = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/') -replace '^Partials/|\.cshtml$',''
        if ($viewOwners.ContainsKey($name)) { throw "$owner and $($viewOwners[$name]) both supply the view $name." }
        $viewOwners[$name] = $owner
        $views += [pscustomobject]@{ Owner=$owner; File=$file.FullName }
    }
}
$pattern = '(?:<partial\s+name\s*=\s*|(?:RenderPartialAsync|PartialAsync)\(\s*|\bLayout\s*=\s*)"([^"]+)"'
foreach ($view in $views) {
    foreach ($reference in [regex]::Matches([IO.File]::ReadAllText($view.File), $pattern)) {
        $name = $reference.Groups[1].Value -replace '^(?:~?/)?Views/(?:Partials/)?|\.cshtml$',''
        if ($viewOwners.ContainsKey($name) -and $viewOwners[$name] -ne $view.Owner) {
            throw "$($view.File) renders $name owned by $($viewOwners[$name]). Use a presentation contract."
        }
    }
}
$assetPattern = '(?:/App_Plugins|/dist)/[A-Za-z0-9_./-]+'
foreach ($source in $views + $assetSources) {
    foreach ($reference in [regex]::Matches([IO.File]::ReadAllText($source.File), $assetPattern)) {
        $url = $reference.Value
        if ($assets.ContainsKey($url) -and $assets[$url] -ne $source.Owner) {
            throw "$($source.File) loads $url owned by $($assets[$url]). Register the asset from its owner."
        }
    }
}
# A document type may refer to the public model of an external package, such as AppBlocks.
# Optional AppHost children and templates are contributed by the plugin that installs them.
$snapshot = (Resolve-Path (Join-Path $repo 'Migrations/*-Current')).Path
$owners = @{}
$templates = @{}
$types = @()
foreach ($project in $projects) {
    $owner = $project.Directory.Parent.Name
    foreach ($folder in 'uSync/Templates','uSync/ContentTypes','Schema/ContentTypes','uSync/DataTypes','Schema/DataTypes') {
        foreach ($file in Get-ChildItem -LiteralPath "$snapshot/$owner/$folder" -Filter '*.config' -File -Recurse -ErrorAction SilentlyContinue) {
            $item = ([xml][IO.File]::ReadAllText($file.FullName)).DocumentElement
            $owners[$item.GetAttribute('Key')] = $owner
            if ($item.LocalName -eq 'Template') { $templates[$item.GetAttribute('Alias')] = $owner }
            if ($item.LocalName -eq 'ContentType') { $types += [pscustomobject]@{ Owner=$owner; File=$file.FullName; Xml=$item } }
        }
    }
}
foreach ($type in $types) {
    $defaultTemplate = $type.Xml.SelectSingleNode('Info/DefaultTemplate')
    if ($defaultTemplate -and ($owner = $templates[$defaultTemplate.InnerText]) -and $owner -ne $type.Owner) {
        throw "$($type.File) defaults to $($defaultTemplate.InnerText) owned by $owner."
    }
    foreach ($definition in $type.Xml.SelectNodes('GenericProperties/GenericProperty/Definition|Info/Compositions/Composition')) {
        $key = if ($definition.HasAttribute('Key')) { $definition.GetAttribute('Key') } else { $definition.InnerText }
        $owner = $owners[$key]
        if ($owner -and $owner -ne $type.Owner) {
            throw "$($type.File) requires a $($definition.LocalName) owned by $owner ($key). Give the property or composition an independently installed definition."
        }
    }
    foreach ($child in $type.Xml.SelectNodes('Structure/ContentType|Info/AllowedTemplates/Template')) {
        $owner = $owners[$child.GetAttribute('Key')]
        if ($owner -and $owner -ne $type.Owner) {
            throw "$($type.File) includes $($child.InnerText) from $owner. Move this relationship to its contributor."
        }
    }
}
Write-Output "Checked $(@($projects).Count) features, $($views.Count) Razor views, $($assets.Count) web assets and $($types.Count) document type definitions."
