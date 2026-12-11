param([Parameter(Mandatory)][string] $Package)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$snapshot = (Resolve-Path (Join-Path $repo 'Migrations/*-Current')).Path
$plugins = @(Get-ChildItem (Join-Path $repo 'plugins/*/src/AppHost.*.csproj') | ForEach-Object { $_.Directory.Parent.Name })
function Test-EmbeddedExport($archive, $framework, $assemblyName, $source) {
    $entry = $archive.GetEntry("lib/$framework/$assemblyName.dll")
    if (!$entry) { throw "Missing assembly $assemblyName." }
    $stream = $entry.Open()
    $buffer = [IO.MemoryStream]::new()
    try {
        $stream.CopyTo($buffer)
        $assembly = [Reflection.Assembly]::Load($buffer.ToArray())
    } finally { $stream.Dispose(); $buffer.Dispose() }
    $manifest = $assembly.GetManifestResourceStream('Microsoft.Extensions.FileProviders.Embedded.Manifest.xml')
    if (!$manifest) { throw "$assemblyName has no embedded files manifest." }
    try { $xml = [xml]::new(); $xml.Load($manifest) } finally { $manifest.Dispose() }
    if (!$source) { return }
    $folder = Split-Path -Leaf $source
    $root = $xml.SelectSingleNode("/Manifest/FileSystem/Directory[@Name='$folder']")
    if (!$root) { throw "$assemblyName has no embedded $folder directory." }
    $files = @($root.SelectNodes('.//File'))
    if ($files.Count -ne @(Get-ChildItem -LiteralPath $source -Recurse -File -Filter '*.config').Count) {
        throw "$assemblyName has a different number of embedded items than $source."
    }
    foreach ($file in $files) {
        $relative = $file.GetAttribute('Name')
        for ($parent = $file.ParentNode; $parent -ne $root; $parent = $parent.ParentNode) {
            $relative = $parent.GetAttribute('Name') + '/' + $relative
        }
        $stream = $assembly.GetManifestResourceStream($file.ResourcePath)
        try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
        if ($hash -ne (Get-FileHash -LiteralPath (Join-Path $source $relative)).Hash) {
            throw "$assemblyName embeds different content at $folder/$relative."
        }
    }
}

$archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Package).Path)
try {
    $library = @($archive.Entries | Where-Object FullName -like 'lib/*/UmbracoAppHost.dll')
    if ($library.Count -ne 1) { throw "Expected one UmbracoAppHost library in $Package." }
    $framework = $library[0].FullName.Split('/')[1]
    $dependency = 'AurorisNet.IdentityServer.Directory'
    $pins = [xml](Get-Content -Raw -LiteralPath (Join-Path $repo 'Directory.Packages.props'))
    $pin = $pins.SelectSingleNode("//PackageVersion[@Include='$dependency']").Version
    $reader = [IO.StreamReader]::new($archive.GetEntry('AurorisNet.Umbraco.AppHost.nuspec').Open())
    try { $spec = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    $packed = @($spec.package.metadata.dependencies.group.dependency | Where-Object id -eq $dependency)
    if ($packed.Count -ne 1 -or $packed[0].version -ne $pin) { throw "$dependency must be packed at its central version $pin." }
    foreach ($forwardEntryName in @('build/AurorisNet.Umbraco.AppHost.props', 'buildMultiTargeting/AurorisNet.Umbraco.AppHost.props')) {
        $forwardEntry = $archive.GetEntry($forwardEntryName)
        if ($forwardEntry) {
            $forwardReader = [IO.StreamReader]::new($forwardEntry.Open())
            try { $forwardXml = [xml]$forwardReader.ReadToEnd() } finally { $forwardReader.Dispose() }
            if (!@($forwardXml.SelectNodes('//Import') | Where-Object { $_.GetAttribute('Project').Replace('\', '/') -eq '../buildTransitive/AurorisNet.Umbraco.AppHost.props' }).Count) {
                throw "$forwardEntryName must forward to ../buildTransitive/AurorisNet.Umbraco.AppHost.props so direct consumers are not shadowed."
            }
        }
    }
    $propsEntry = $archive.GetEntry('buildTransitive/AurorisNet.Umbraco.AppHost.props')
    if (!$propsEntry) { throw 'Missing buildTransitive/AurorisNet.Umbraco.AppHost.props.' }
    $propsReader = [IO.StreamReader]::new($propsEntry.Open())
    try { $propsXml = [xml]$propsReader.ReadToEnd() } finally { $propsReader.Dispose() }
    if (!$propsXml.SelectSingleNode("//Target[@Name='PublishAppHostSiteSchema']")) { throw 'buildTransitive/AurorisNet.Umbraco.AppHost.props is missing PublishAppHostSiteSchema.' }
    if (!@($propsXml.SelectNodes('//Import') | Where-Object { $_.GetAttribute('Project') -like '../bundled/*.props' }).Count) {
        throw 'buildTransitive/AurorisNet.Umbraco.AppHost.props is missing bundled component .props imports.'
    }
    $targetsEntry = $archive.GetEntry('buildTransitive/AurorisNet.Umbraco.AppHost.targets')
    if ($targetsEntry) {
        $targetsReader = [IO.StreamReader]::new($targetsEntry.Open())
        try { $targetsXml = [xml]$targetsReader.ReadToEnd() } finally { $targetsReader.Dispose() }
        if (@($targetsXml.SelectNodes('//Import') | Where-Object { $_.GetAttribute('Project') -like '*.props' }).Count) {
            throw 'buildTransitive/AurorisNet.Umbraco.AppHost.targets must not import .props files.'
        }
    }
    Test-EmbeddedExport $archive $framework 'UmbracoAppHost' (Join-Path $snapshot 'uSync')
    # Each bundled AppBlocks project with a Schema folder installs its definitions from its embedded files manifest.
    $bundled = (& dotnet msbuild (Join-Path $repo 'src/UmbracoAppHost/UmbracoAppHost.csproj') -getItem:BundledProject | ConvertFrom-Json).Items.BundledProject
    if ($LASTEXITCODE) { throw 'Could not read the BundledProject items of UmbracoAppHost.csproj.' }
    $components = @($bundled | Where-Object { Test-Path -LiteralPath (Join-Path (Split-Path -Parent $_.FullPath) 'Schema') } | ForEach-Object Filename | Sort-Object -Unique)
    if ('AppBlocks' -notin $components) { throw "Expected AppBlocks among the bundled projects with a schema, found: $($components -join ', ')." }
    foreach ($component in $components) { Test-EmbeddedExport $archive $framework $component }
    $expected = @{ 'usync.config' = (Get-FileHash -LiteralPath (Join-Path $snapshot 'uSync/usync.config')).Hash }
    foreach ($plugin in $plugins) {
        if (!$archive.GetEntry("lib/$framework/UmbracoAppHost.$plugin.dll")) { throw "$Package is missing $plugin." }
        $relationships = Join-Path $snapshot "$plugin/Relationships"
        if (Test-Path -LiteralPath $relationships) { Test-EmbeddedExport $archive $framework "UmbracoAppHost.$plugin" $relationships }
        $root = Join-Path $snapshot "$plugin/uSync"
        if (!(Test-Path -LiteralPath $root)) {
            if ((Test-Path "$snapshot/$plugin/Schema") -or (Test-Path "$repo/plugins/$plugin/src/Views")) {
                Test-EmbeddedExport $archive $framework "UmbracoAppHost.$plugin"
            }
            continue
        }
        Test-EmbeddedExport $archive $framework "UmbracoAppHost.$plugin" $root
        $inventory = @{}
        foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File -Filter '*.config') {
            $path = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
            if ($expected.ContainsKey($path)) { throw "Multiple plugins ship $path." }
            $expected[$path] = $inventory[$path] = (Get-FileHash -LiteralPath $file.FullName).Hash
        }
        foreach ($prefix in 'content/uSync/', "contentFiles/any/$framework/uSync/") {
            $entry = $archive.GetEntry("${prefix}.apphost-UmbracoAppHost.$plugin.files")
            if (!$entry) { throw "Missing inventory for $plugin at $prefix." }
            $reader = [IO.StreamReader]::new($entry.Open())
            try { $lines = @($reader.ReadToEnd() -split '\r?\n' | Where-Object { $_ }) } finally { $reader.Dispose() }
            $wanted = @($inventory.Keys | ForEach-Object { $inventory[$_] + [char]9 + $_ })
            if (Compare-Object ($lines | Sort-Object) ($wanted | Sort-Object)) { throw "Incorrect inventory for $plugin at $prefix." }
        }
    }
    foreach ($prefix in 'content/uSync/', "contentFiles/any/$framework/uSync/") {
        $files = @($archive.Entries | Where-Object { $_.FullName.StartsWith($prefix) -and $_.FullName.EndsWith('.config') })
        if ($files.Count -ne $expected.Count) { throw "Expected $($expected.Count) uSync files at $prefix, got $($files.Count)." }
        foreach ($entry in $files) {
            $path = $entry.FullName.Substring($prefix.Length)
            $stream = $entry.Open()
            try { $hash = (Get-FileHash -InputStream $stream).Hash } finally { $stream.Dispose() }
            if ($hash -ne $expected[$path]) { throw "$prefix$path differs from Current." }
        }
    }
    Write-Output "Verified $($components.Count) AppBlocks schemas, $($plugins.Count) plugins and $($expected.Count) uSync files in $Package."
} finally { $archive.Dispose() }
