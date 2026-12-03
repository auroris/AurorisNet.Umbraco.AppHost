param(
    [Parameter(Mandatory)][string] $Directory,
    [Parameter(Mandatory)][string] $HostId,
    [Parameter(Mandatory)][string] $Components,
    [string] $PublishedVersions,
    [string] $HostProps
)
$ErrorActionPreference = 'Stop'
# NuGet normalizes versions in filenames, including dropping build metadata.
$specs = @{}
foreach ($file in Get-ChildItem -LiteralPath $Directory -Filter '*.nuspec' -Exclude 'bundled.nuspec') {
    $document = [xml](Get-Content -Raw -LiteralPath $file.FullName)
    $specs[$document.package.metadata.id] = $document
}
$spec = $specs[$HostId]
if ($HostProps -and (Test-Path -LiteralPath $HostProps)) {
    foreach ($entry in @($spec.package.files.file | Where-Object { $_.target.Replace('\', '/').TrimStart('/') -eq "buildTransitive/$HostId.props" })) {
        $null = $spec.package.files.RemoveChild($entry)
    }
    $propsFile = $spec.CreateElement('file', $spec.DocumentElement.NamespaceURI)
    $propsFile.SetAttribute('src', (Resolve-Path -LiteralPath $HostProps).Path)
    $propsFile.SetAttribute('target', "buildTransitive/$HostId.props")
    $null = $spec.package.files.AppendChild($propsFile)
}
$group = $spec.package.metadata.dependencies.group
$imports = [xml]'<Project />'
$dependencies = @{}
# Local source checkouts can have development-only versions. Consumers restore the centrally pinned releases.
$pins = @{}
foreach ($pair in ($PublishedVersions -split ',' | Where-Object { $_ })) {
    $id, $version = $pair -split '=', 2
    $pins[$id] = $version
}
$bundledIds = @($Components.Split(',') | ForEach-Object { "AurorisNet.Umbraco.$_" })
foreach ($dependency in @($group.dependency)) {
    if ($pins.ContainsKey($dependency.id)) { $dependency.version = $pins[$dependency.id] }
    if ($dependency.id -eq $HostId -or $dependency.id -in $bundledIds -or $dependency.id -like 'AurorisNet.Umbraco.AppBlocks*') {
        $null = $group.RemoveChild($dependency)
    } else {
        $dependencies[$dependency.id] = $dependency.version
    }
}

$exportPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $spec.package.files.file) { [void]$exportPaths.Add($entry.target.Replace('\', '/').TrimStart('/')) }
foreach ($component in $Components.Split(',')) {
    $id = "AurorisNet.Umbraco.$component"
    $componentSpec = $specs[$id]
    $componentGroup = $componentSpec.package.metadata.dependencies.group
    if ($group.targetFramework -ne $componentGroup.targetFramework) { throw "Framework mismatch for $id." }
    foreach ($dependency in $componentGroup.dependency) {
        if ($pins.ContainsKey($dependency.id)) { $dependency.version = $pins[$dependency.id] }
        if ($dependency.id -eq $HostId -or $dependency.id -in $bundledIds -or $dependency.id -like 'AurorisNet.Umbraco.AppBlocks*') { continue }
        if ($dependencies.ContainsKey($dependency.id)) {
            if ($dependencies[$dependency.id] -ne $dependency.version) { throw "Conflicting versions of $($dependency.id) in $HostId and $id." }
        } else {
            $null = $group.AppendChild($spec.ImportNode($dependency, $true))
            $dependencies[$dependency.id] = $dependency.version
        }
    }

    foreach ($rule in @($componentSpec.package.metadata.contentFiles.files | Where-Object { $_ -and $_.include -like 'any/*/uSync/*' })) {
        $destination = $spec.package.metadata.contentFiles
        if (!$destination) {
            $destination = $spec.CreateElement('contentFiles', $spec.DocumentElement.NamespaceURI)
            $null = $spec.package.metadata.AppendChild($destination)
        }
        $null = $destination.AppendChild($spec.ImportNode($rule, $true))
    }
    foreach ($file in $componentSpec.package.files.file) {
        $target = $file.target.Replace('\', '/').TrimStart('/')
        if ($target -like 'lib/*' -or $target -like 'content/uSync/*' -or $target -like 'contentFiles/any/*/uSync/*') {
            if ($target -match '^(content|contentFiles)/' -and !$exportPaths.Add($target)) { throw "Duplicate packaged uSync path $target in $id." }
            $null = $spec.package.files.AppendChild($spec.ImportNode($file, $true))
        } elseif ($target -match '^(build|buildMultiTargeting|buildTransitive|staticwebassets)/') {
            # Preserve the paths between each Razor SDK manifest and the assets it describes.
            $copy = $spec.ImportNode($file, $true)
            $copy.SetAttribute('target', "bundled/$component/$target")
            $null = $spec.package.files.AppendChild($copy)
            if ($target -in "buildTransitive/$id.props", "buildTransitive/$id.targets") {
                $import = $imports.CreateElement('Import')
                $import.SetAttribute('Project', "../bundled/$component/$target")
                $null = $imports.DocumentElement.AppendChild($import)
            }
        }
    }
}
if ($imports.DocumentElement.HasChildNodes) {
    $path = Join-Path $Directory "$HostId.targets"
    $imports.Save($path)
    $file = $spec.CreateElement('file', $spec.DocumentElement.NamespaceURI)
    $file.SetAttribute('src', $path)
    $file.SetAttribute('target', "buildTransitive/$HostId.targets")
    $null = $spec.package.files.AppendChild($file)
}
$spec.Save((Join-Path $Directory 'bundled.nuspec'))
