# Read the same embedded uSync and schema files that the site's build carries. Reading the PE
# resources as data keeps the developer's binaries unlocked and does not start the application.
function Read-EmbeddedBytes($Section, [int] $Offset) {
    $reader = $Section.GetReader($Offset, $Section.Length - $Offset)
    return $reader.ReadBytes($reader.ReadInt32())
}

function Read-EmbeddedXml($Section, [int] $Offset) {
    $reader = $Section.GetReader($Offset, $Section.Length - $Offset)
    return [xml]$reader.ReadUTF8($reader.ReadInt32()).TrimStart([char]0xfeff)
}

function Test-ImplementsInterface($Metadata, [string] $Namespace, [string] $Name) {
    foreach ($typeHandle in $Metadata.TypeDefinitions) {
        $type = $Metadata.GetTypeDefinition($typeHandle)
        foreach ($implHandle in $type.GetInterfaceImplementations()) {
            $iface = $Metadata.GetInterfaceImplementation($implHandle).Interface
            if ($iface.Kind -eq [System.Reflection.Metadata.HandleKind]::TypeReference) {
                $typeRef = $Metadata.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$iface)
                if ($Metadata.GetString($typeRef.Namespace) -eq $Namespace -and $Metadata.GetString($typeRef.Name) -eq $Name) {
                    return $true
                }
            } elseif ($iface.Kind -eq [System.Reflection.Metadata.HandleKind]::TypeDefinition) {
                $typeDef = $Metadata.GetTypeDefinition([System.Reflection.Metadata.TypeDefinitionHandle]$iface)
                if ($Metadata.GetString($typeDef.Namespace) -eq $Namespace -and $Metadata.GetString($typeDef.Name) -eq $Name) {
                    return $true
                }
            }
        }
    }
    return $false
}

function Test-ReferencesThemeRegistration($Metadata) {
    foreach ($refHandle in $Metadata.TypeReferences) {
        $typeRef = $Metadata.GetTypeReference($refHandle)
        if ($Metadata.GetString($typeRef.Namespace) -eq 'UmbracoAppHost.Themes') {
            $name = $Metadata.GetString($typeRef.Name)
            if ($name -in @('ThemeLibrary', 'SiteThemeExtensions')) {
                return $true
            }
        }
    }
    return $false
}

function Get-EmbeddedThemeViews([string] $BuildOutput, [string] $HostAssembly) {
    # Extracts top-level Views/*.cshtml from published ThemeLibrary assemblies in SharedViews.Ordered precedence order
    # (foundation IAppHostPlugin assemblies first, IUmbracoAppHost application assembly second, downstream ThemeLibrary
    # assemblies third) so app/Views/ carries the exact winning Razor files before build.json records appFiles hashes.
    $hostBaseName = if ($HostAssembly) { [IO.Path]::GetFileNameWithoutExtension($HostAssembly) } else { '' }
    $libraries = @()
    foreach ($dll in Get-ChildItem -LiteralPath $BuildOutput -Filter '*.dll' -File) {
        $stream = $dll.OpenRead()
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            try { if (!$pe.HasMetadata) { continue } }
            catch [BadImageFormatException] { continue }
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $offsets = @{}
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if ($resource.Implementation.IsNil) { $offsets[$metadata.GetString($resource.Name)] = [int]$resource.Offset }
            }
            $manifest = 'Microsoft.Extensions.FileProviders.Embedded.Manifest.xml'
            if (!$offsets.ContainsKey($manifest)) { continue }

            $tier = $null
            if (Test-ImplementsInterface $metadata 'UmbracoAppHost' 'IAppHostPlugin') {
                $tier = if ($dll.BaseName -like 'UmbracoAppHost.*') { 0 } else { 1 }
            } elseif ($hostBaseName -and $dll.BaseName.Equals($hostBaseName, [StringComparison]::OrdinalIgnoreCase) -and (Test-ImplementsInterface $metadata 'UmbracoAppHost' 'IUmbracoAppHost')) {
                $tier = 2
            } elseif (Test-ReferencesThemeRegistration $metadata) {
                $tier = 3
            } else {
                continue
            }

            $section = $pe.GetSectionData($pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress)
            $files = Read-EmbeddedXml $section $offsets[$manifest]
            $entries = @()
            foreach ($file in $files.SelectNodes("/Manifest/FileSystem/Directory[translate(@Name, 'VIEWS', 'views')='views']/File")) {
                $name = $file.GetAttribute('Name')
                if (!$name.EndsWith('.cshtml', [StringComparison]::OrdinalIgnoreCase) -or $name.Equals('_ViewImports.cshtml', [StringComparison]::OrdinalIgnoreCase)) { continue }
                $resourcePath = if ($file.HasAttribute('ResourcePath')) { $file.GetAttribute('ResourcePath') } else { [string]$file.ResourcePath }
                if (!$resourcePath -or !$offsets.ContainsKey($resourcePath)) { continue }
                $entries += [pscustomobject]@{
                    Name = $name
                    Bytes = [byte[]](Read-EmbeddedBytes $section $offsets[$resourcePath])
                }
            }
            if ($entries.Count -gt 0) {
                $libraries += [pscustomobject]@{
                    Tier = $tier
                    Assembly = $dll.BaseName
                    Views = $entries
                }
            }
        } finally {
            $pe.Dispose()
            $stream.Dispose()
        }
    }

    $winners = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($library in ($libraries | Sort-Object Tier, Assembly)) {
        foreach ($view in $library.Views) {
            $winners[$view.Name] = $view
        }
    }
    return @($winners.Values | Sort-Object Name)
}

function Get-ExportOwners([string] $BuildOutput, [string] $HostAssembly) {
    $owners = @{}
    $relationships = @{}
    foreach ($dll in Get-ChildItem -LiteralPath $BuildOutput -Filter '*.dll' -File) {
        $stream = $dll.OpenRead()
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            try { if (!$pe.HasMetadata) { continue } }
            catch [BadImageFormatException] { continue } # A publish can carry native libraries.
            $metadata = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $offsets = @{}
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if ($resource.Implementation.IsNil) { $offsets[$metadata.GetString($resource.Name)] = [int]$resource.Offset }
            }
            $manifest = 'Microsoft.Extensions.FileProviders.Embedded.Manifest.xml'
            if (!$offsets.ContainsKey($manifest)) { continue }
            $section = $pe.GetSectionData($pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress)
            $files = Read-EmbeddedXml $section $offsets[$manifest]
            foreach ($file in $files.SelectNodes("/Manifest/FileSystem/Directory[@Name='Schema' or @Name='uSync' or @Name='Relationships']//File")) {
                if ([IO.Path]::GetExtension($file.Name) -notin '.config', '.xml' -or $file.Name -eq 'usync.config') { continue }
                $directory = $file.ParentNode
                $path = $file.Name
                while ($directory.ParentNode.LocalName -eq 'Directory') {
                    $path = $directory.GetAttribute('Name') + '/' + $path
                    $directory = $directory.ParentNode
                }
                if ($directory.Name -eq 'uSync' -and $dll.BaseName -eq $HostAssembly) { continue }
                $xml = Read-EmbeddedXml $section $offsets[$file.ResourcePath]
                if ($directory.GetAttribute('Name') -eq 'Relationships') {
                    $key = $xml.DocumentElement.GetAttribute('Key')
                    foreach ($xpath in 'Structure/ContentType','Info/AllowedTemplates/Template') {
                        foreach ($entry in $xml.DocumentElement.SelectNodes($xpath)) {
                            $relationships[$key] += @([pscustomobject]@{ Assembly = $dll.BaseName; XPath = $xpath; Entry = $entry })
                        }
                    }
                    continue
                }
                $key = $xml.DocumentElement.GetAttribute('Key')
                $alias = $xml.DocumentElement.GetAttribute('Alias')
                if ($directory.Name -eq 'Schema' -and $file.Name -like '*.xml') {
                    $key = if ($xml.DocumentElement.LocalName -eq 'DocumentType') { $xml.DocumentElement.Info.Key } else { $xml.DocumentElement.GetAttribute('Definition') }
                    $alias = if ($xml.DocumentElement.LocalName -eq 'DocumentType') { $xml.DocumentElement.Info.Alias } else { $xml.DocumentElement.GetAttribute('Name') }
                    $path = [IO.Path]::ChangeExtension($path, '.config')
                }
                $owner = [pscustomobject]@{ Assembly = $dll.BaseName; Source = $directory.GetAttribute('Name'); Path = $path; Alias = $alias; Xml = $xml.DocumentElement.OuterXml; Relationships = @() }
                $ids = @($path, $key)
                if ($xml.DocumentElement.LocalName -eq 'Language') { $ids += "Language/$($xml.DocumentElement.IsoCode)" }
                foreach ($id in $ids | Where-Object { $_ }) {
                    # A site-owned definition may intentionally override an AppBlocks schema with the same identity.
                    if (!$owners.ContainsKey($id) -or $owner.Source -eq 'uSync') { $owners[$id] = $owner }
                }
            }
        } finally { $pe.Dispose(); $stream.Dispose() }
    }
    foreach ($key in $relationships.Keys) {
        if ($owners.ContainsKey($key)) { $owners[$key].Relationships = $relationships[$key] }
    }
    return $owners
}
