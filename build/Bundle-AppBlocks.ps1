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
# Remove SDK-generated build/$HostId.props and buildMultiTargeting/$HostId.props so NuGet never shadows
# buildTransitive/$HostId.props for direct PackageReference consumers; keep build/Microsoft.AspNetCore.StaticWebAssets.props.
$hasHostStaticAssets = [bool]($spec.package.files.file | Where-Object { $_.target.Replace('\', '/').TrimStart('/') -eq 'build/Microsoft.AspNetCore.StaticWebAssets.props' })
foreach ($entry in @($spec.package.files.file | Where-Object { $_.target.Replace('\', '/').TrimStart('/') -in @("build/$HostId.props", "buildMultiTargeting/$HostId.props", "buildTransitive/$HostId.props") })) {
    $null = $spec.package.files.RemoveChild($entry)
}
$propsImports = if ($HostProps -and (Test-Path -LiteralPath $HostProps)) {
    [xml](Get-Content -Raw -LiteralPath $HostProps)
} else {
    $emptyProps = [xml]'<Project />'
    if ($hasHostStaticAssets) {
        $staticImport = $emptyProps.CreateElement('Import')
        $staticImport.SetAttribute('Project', '..\build\Microsoft.AspNetCore.StaticWebAssets.props')
        $staticImport.SetAttribute('Condition', "Exists('..\build\Microsoft.AspNetCore.StaticWebAssets.props')")
        $null = $emptyProps.DocumentElement.AppendChild($staticImport)
    }
    $emptyProps
}
$group = $spec.package.metadata.dependencies.group
$targetsImports = [xml]'<Project />'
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
            if ($target -eq "buildTransitive/$id.props") {
                $import = $propsImports.CreateElement('Import', $propsImports.DocumentElement.NamespaceURI)
                $import.SetAttribute('Project', "../bundled/$component/$target")
                $null = $propsImports.DocumentElement.AppendChild($import)
            } elseif ($target -eq "buildTransitive/$id.targets") {
                $import = $targetsImports.CreateElement('Import')
                $import.SetAttribute('Project', "../bundled/$component/$target")
                $null = $targetsImports.DocumentElement.AppendChild($import)
            }
        }
    }
}
if ($propsImports.DocumentElement.HasChildNodes) {
    $propsPath = Join-Path $Directory "$HostId.props"
    $propsImports.Save($propsPath)
    $propsFile = $spec.CreateElement('file', $spec.DocumentElement.NamespaceURI)
    $propsFile.SetAttribute('src', $propsPath)
    $propsFile.SetAttribute('target', "buildTransitive/$HostId.props")
    $null = $spec.package.files.AppendChild($propsFile)

    # Emit forwarding build/$HostId.props and buildMultiTargeting/$HostId.props importing ../buildTransitive/$HostId.props
    # so direct PackageReference consumers receive buildTransitive/$HostId.props without NuGet shadowing or NU5129 warnings.
    $forwardProps = [xml]'<Project><Import Project="../buildTransitive/PLACEHOLDER" /></Project>'
    $forwardProps.DocumentElement.Import.SetAttribute('Project', "../buildTransitive/$HostId.props")
    $forwardPropsPath = Join-Path $Directory "$HostId.forward.props"
    $forwardProps.Save($forwardPropsPath)
    foreach ($folder in @('build', 'buildMultiTargeting')) {
        $forwardFile = $spec.CreateElement('file', $spec.DocumentElement.NamespaceURI)
        $forwardFile.SetAttribute('src', $forwardPropsPath)
        $forwardFile.SetAttribute('target', "$folder/$HostId.props")
        $null = $spec.package.files.AppendChild($forwardFile)
    }
}
if ($targetsImports.DocumentElement.HasChildNodes) {
    foreach ($entry in @($spec.package.files.file | Where-Object { $_.target.Replace('\', '/').TrimStart('/') -in @("build/$HostId.targets", "buildMultiTargeting/$HostId.targets", "buildTransitive/$HostId.targets") })) {
        $null = $spec.package.files.RemoveChild($entry)
    }
    $path = Join-Path $Directory "$HostId.targets"
    $targetsImports.Save($path)
    $file = $spec.CreateElement('file', $spec.DocumentElement.NamespaceURI)
    $file.SetAttribute('src', $path)
    $file.SetAttribute('target', "buildTransitive/$HostId.targets")
    $null = $spec.package.files.AppendChild($file)
}
$spec.Save((Join-Path $Directory 'bundled.nuspec'))
