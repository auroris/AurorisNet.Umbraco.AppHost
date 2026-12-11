# Read the same embedded uSync and schema files that the site's build carries. Reading the PE
# resources as data keeps the developer's binaries unlocked and does not start the application.
function Read-EmbeddedXml($Section, [int] $Offset) {
    $reader = $Section.GetReader($Offset, $Section.Length - $Offset)
    return [xml]$reader.ReadUTF8($reader.ReadInt32()).TrimStart([char]0xfeff)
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
            foreach ($file in $files.SelectNodes("/Manifest/FileSystem/Directory[@Name='Schema' or @Name='uSync' or @Name='Relationships']//File | /Manifest/FileSystem/Directory[@Name='Features']/Directory/Directory[@Name='Schema' or @Name='uSync' or @Name='Relationships']//File")) {
                if ([IO.Path]::GetExtension($file.Name) -notin '.config', '.xml' -or $file.Name -eq 'usync.config') { continue }
                $directory = $file.ParentNode
                $path = $file.Name
                while ($directory.GetAttribute('Name') -notin 'Schema','uSync','Relationships') {
                    $path = $directory.GetAttribute('Name') + '/' + $path
                    $directory = $directory.ParentNode
                }
                $ownerName = $dll.BaseName
                if ($directory.ParentNode.ParentNode.Name -eq 'Features') { $ownerName += '.' + $directory.ParentNode.Name }
                if ($directory.Name -eq 'uSync' -and $dll.BaseName -eq $HostAssembly) { continue }
                $xml = Read-EmbeddedXml $section $offsets[$file.ResourcePath]
                if ($directory.GetAttribute('Name') -eq 'Relationships') {
                    $key = $xml.DocumentElement.GetAttribute('Key')
                    foreach ($xpath in 'Structure/ContentType','Info/AllowedTemplates/Template') {
                        foreach ($entry in $xml.DocumentElement.SelectNodes($xpath)) {
                            $relationships[$key] += @([pscustomobject]@{ Assembly = $ownerName; XPath = $xpath; Entry = $entry })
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
                $owner = [pscustomobject]@{ Assembly = $ownerName; Source = $directory.GetAttribute('Name'); Path = $path; Alias = $alias; Xml = $xml.DocumentElement.OuterXml; Relationships = @() }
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
