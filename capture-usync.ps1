#Requires -Version 7.0
# Preview changes by default. Passing exact paths copies the selected definitions to the project's saved export.
[CmdletBinding(SupportsShouldProcess)]
param(
    [string] $InstanceRoot = (Join-Path $PSScriptRoot reference),
    [string[]] $Path = @(),
    [Alias('Plugin')][string] $Owner,
    [string] $Release,
    [string] $Ledger
)
. (Join-Path $PSScriptRoot 'deployment/SiteTools.ps1')
. (Join-Path $PSScriptRoot 'deployment/Read-ExportOwners.ps1')

function Remove-ContributedGridBlocks($Xml, $Source, $Allowances, $Owners) {
    if (!$Allowances -or !$Xml.SelectSingleNode("Info[EditorAlias='Umbraco.BlockGrid']")) { return $false }
    $aliases = @($Allowances | Where-Object {
        if ($_['DataTypeKey']) { $_['DataTypeKey'] -eq $Xml.GetAttribute('Key') } else { $_['DataType'] -eq $Source.GetAttribute('Alias') }
    } | ForEach-Object ElementType)
    if (!$aliases.Count) { return $false }
    $node = $Xml.SelectSingleNode('Config')
    $sourceNode = $Source.SelectSingleNode('Config')
    if (!$node -or !$sourceNode) { return $false }
    $config = [System.Text.Json.Nodes.JsonNode]::Parse($node.InnerText)
    $original = [System.Text.Json.Nodes.JsonNode]::Parse($sourceNode.InnerText)
    $owned = @($original['blocks'] | Where-Object { $_ } | ForEach-Object { [string]$_['contentElementTypeKey'] })
    $omit = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $blocks = $config['blocks']
    foreach ($block in @($blocks)) {
        $element = [string]$block['contentElementTypeKey']
        if ($element -and $element -notin $owned -and $Owners.ContainsKey($element)) {
            $type = ([xml]$Owners[$element].Xml).DocumentElement
            if ($type.GetAttribute('Alias') -in $aliases) {
                [void]$omit.Add($element)
                [void]$blocks.Remove($block)
            }
        }
    }
    if (!$omit.Count) { return $false }
    foreach ($block in $blocks) {
        foreach ($area in $block['areas']) {
            $allowed = $area['specifiedAllowance']
            foreach ($entry in @($allowed | Where-Object { $_ })) {
                if ($omit.Contains([string]$entry['elementTypeKey'])) { [void]$allowed.Remove($entry) }
            }
        }
    }
    $node.InnerText = if ([System.Text.Json.Nodes.JsonNode]::DeepEquals($config, $original)) { $sourceNode.InnerText }
        else { $config.ToJsonString([System.Text.Json.JsonSerializerOptions]@{ WriteIndented = $true }) }
    return $true
}

function Restore-SourceChildOrder($Xml, $Source, $Relationships) {
    $result = @{ Changed = $false; Review = $null }
    $children = $Xml.SelectNodes('Structure/ContentType')
    if (!$children.Count) { return $result }
    $working = @{}
    foreach ($child in $children) {
        $key = $child.GetAttribute('Key')
        $order = 0
        if (!$key -or $working.ContainsKey($key) -or ![int]::TryParse($child.GetAttribute('SortOrder'), [ref]$order)) { return $result }
        $working[$key] = $child
    }

    # A plugin may be absent from this site even when its assembly exists in the build.
    $links = @($Relationships | Where-Object { $_.XPath -eq 'Structure/ContentType' -and $working.ContainsKey($_.Entry.GetAttribute('Key')) })
    $expected = @($Source.SelectNodes('Structure/ContentType')) + @($links | ForEach-Object Entry)
    $rank = 0
    foreach ($entry in $expected) {
        if (![int]::TryParse($entry.GetAttribute('SortOrder'), [ref]$rank)) { return $result }
    }
    $ordered = @($expected | Sort-Object { [int]$_.GetAttribute('SortOrder') } -Stable)
    # Umbraco stores the ordered children at consecutive indices. Only undo that exact projection.
    $compacted = $ordered.Count -eq $children.Count
    for ($index = 0; $compacted -and $index -lt $ordered.Count; $index++) {
        $child = $working[$ordered[$index].GetAttribute('Key')]
        $compacted = $null -ne $child -and [int]$child.GetAttribute('SortOrder') -eq $index
    }
    if ($compacted) {
        foreach ($entry in $ordered) {
            $child = $working[$entry.GetAttribute('Key')]
            $original = $entry.GetAttribute('SortOrder')
            if ($child.GetAttribute('SortOrder') -cne $original) {
                $child.SetAttribute('SortOrder', $original)
                $result.Changed = $true
            }
        }
        return $result
    }

    # An owner edit can move a child across a contributed child even if the contribution kept its number.
    foreach ($link in $links) {
        $linkedKey = $link.Entry.GetAttribute('Key')
        foreach ($entry in $expected) {
            $child = $working[$entry.GetAttribute('Key')]
            if (!$child) { continue }
            $wasBefore = [int]$entry.GetAttribute('SortOrder') -lt [int]$link.Entry.GetAttribute('SortOrder')
            $isBefore = [int]$child.GetAttribute('SortOrder') -lt [int]$working[$linkedKey].GetAttribute('SortOrder')
            if ($wasBefore -ne $isBefore) { $result.Review = $link.Assembly; return $result }
        }
    }
    return $result
}

if ($Release -and !$Ledger -and !$Owner) { throw 'Pass -Ledger for a host release or select a plugin with -Owner.' }
$pluginNames = @(Get-ChildItem (Join-Path $PSScriptRoot 'plugins/*/src/AppHost.*.csproj') | ForEach-Object { $_.Directory.Parent.Name })
if ($Owner -and $Owner -ne 'Host' -and $Owner -notin $pluginNames) { throw "Unknown plugin '$Owner'." }
$appHostKeys = @{}
$ledgers = @(Join-Path $PSScriptRoot 'Migrations/usync-ledger.jsonl') + @(Get-ChildItem (Join-Path $PSScriptRoot 'plugins/*/src/usync-ledger.jsonl') | ForEach-Object { $_.FullName })
foreach ($line in Get-Content -LiteralPath $ledgers) {
    $entry = $line | ConvertFrom-Json
    $appHostKeys[$entry.Key] = $true
}
$working = Get-SafePath $InstanceRoot 'uSync'
$runtimePath = Get-SafePath $InstanceRoot '.apphost/runtime.json'
if (!(Test-Path -LiteralPath $runtimePath) -or !(Test-Path -LiteralPath "$working/usync.config")) {
    throw 'Start the development site once and let uSync export the backoffice change before running capture.'
}
$runtime = Read-JsonFile $runtimePath
$project = $runtime.projectRoot
$reference = [IO.Path]::GetFullPath($project) -eq [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'src/UmbracoAppHost.Web'))
if ($Owner -and $Owner -ne 'Host' -and !$reference) { throw 'Capture a plugin from the reference development site.' }
$export = $runtime.hostExport
$snapshot = (Resolve-Path (Join-Path $PSScriptRoot 'Migrations/*-Current')).Path
$releaseName = Split-Path $snapshot -Leaf
$pluginTargets = @{}
$matchingPluginFiles = @{}
if (!$export) { throw 'This site has no saved project uSync export. Edit installer-owned items in their installer. For a uSync-owned project, create its configured HostExport folder and restart the development site.' }
$projectFiles = @(Get-ChildItem -LiteralPath $project -File -Filter '*.csproj')
if ($projectFiles.Count -ne 1 -or [IO.Path]::GetFullPath($export) -eq [IO.Path]::GetFullPath($runtime.uSyncRoot)) {
    throw 'Use an instance started from a development checkout. A deployed site contains a merged copy of the exports.'
}
$build = Split-Path -Parent $runtime.uSyncRoot
$apps = @(Get-ChildItem -LiteralPath $build -File -Filter '*.runtimeconfig.json')
if ($apps.Count -ne 1) { throw 'Could not identify the host application in the recorded build output. Build and start the development site again.' }
$hostAssembly = $apps[0].Name -replace '\.runtimeconfig\.json$',''
$owners = Get-ExportOwners $build $hostAssembly
$saved = Get-SyncExportFiles $export $working
$current = Get-SyncExportFiles $working -IncludeOwned
$savedKeys = @{}
foreach ($relative in $saved.Keys) {
    $root = ([xml][IO.File]::ReadAllText($saved[$relative])).DocumentElement
    $key = $root.GetAttribute('Key')
    if ($key) { $savedKeys[$key] = $relative }
}
$changes = @{}
$workingKeys = @{}
foreach ($relative in ($current.Keys | Sort-Object)) {
    $xml = ([xml][IO.File]::ReadAllText($current[$relative])).DocumentElement
    $key = $xml.GetAttribute('Key')
    if ($key) { $workingKeys[$key] = @($workingKeys[$key] | Where-Object { $_ }) + $relative }
    $folder = $relative.Split('/')[0]
    $appHostContent = $xml.LocalName -in 'Content','Media','Element' -and $key -and $appHostKeys.ContainsKey($key)
    if (!($appHostContent -and $Release) -and $saved.ContainsKey($relative) -and (Get-TextHash $saved[$relative]) -eq (Get-TextHash $current[$relative])) { continue }
    $identity = if ($xml.LocalName -eq 'Language') { "Language/$($xml.IsoCode)" } else { $key }
    $sourceOwner = if ($identity -and $owners.ContainsKey($identity)) { $owners[$identity] } else { $owners[$relative] }
    $sourcePlugin = if ($sourceOwner -and $sourceOwner.Assembly -like 'UmbracoAppHost.*') { $sourceOwner.Assembly.Substring('UmbracoAppHost.'.Length) }
    $targetPlugin = if ($reference -and $Owner -ne 'Host') {
        if ($sourcePlugin -in $pluginNames) { $sourcePlugin }
        elseif ($Owner -in $pluginNames) { $Owner }
    }
    $note = $null
    $action = 'Copy'
    if ($relative -in $script:RewrittenDefinitions) { continue }
    if ($targetPlugin) {
        $projected = $false
        $changedRelationship = $null
        $relationships = @()
        if ($sourceOwner -and $xml.LocalName -eq 'DataType') {
            $projected = Remove-ContributedGridBlocks $xml ([xml]$sourceOwner.Xml).DocumentElement $runtime['gridAllowances'] $owners
        }
        if ($sourceOwner -and $xml.LocalName -eq 'ContentType') {
            $source = ([xml]$sourceOwner.Xml).DocumentElement
            $relationships = @($sourceOwner.Relationships | Where-Object {
                !$source.SelectSingleNode("$($_.XPath)[@Key='$($_.Entry.GetAttribute('Key'))']")
            })
            $order = Restore-SourceChildOrder $xml $source $relationships
            $projected = $order.Changed
            $changedRelationship = $order.Review
        }
        foreach ($link in $relationships) {
            $linkedKey = [guid]$link.Entry.GetAttribute('Key')
            $entry = $xml.SelectSingleNode("$($link.XPath)[@Key='$linkedKey']")
            if (!$entry) { continue }
            if ($entry.InnerText -ne $link.Entry.InnerText -or $entry.GetAttribute('SortOrder') -ne $link.Entry.GetAttribute('SortOrder')) {
                $changedRelationship = $link.Assembly
            }
            [void]$entry.ParentNode.RemoveChild($entry)
            $projected = $true
        }
        $sourceKind = if ($sourceOwner) { $sourceOwner.Source } else { 'uSync' }
        $file = Get-SafePath $snapshot "$targetPlugin/$sourceKind/$relative"
        $existing = if (Test-Path -LiteralPath $file -PathType Leaf) { ([xml][IO.File]::ReadAllText($file)).DocumentElement }
        if (!$changedRelationship -and $existing -and $existing.OuterXml -ceq $xml.OuterXml) { $matchingPluginFiles[$relative] = $true; continue }
        if ($changedRelationship) { $action = 'Review'; $note = "Edit the contributed relationship in $changedRelationship." }
        elseif ($Owner -and $Owner -ne $targetPlugin) { $action = 'Review'; $note = "Owned by $targetPlugin." }
        elseif ($xml.LocalName -eq 'Empty' -or !$key -or ($sourceOwner -and ($sourceOwner.Path -ne $relative -or !$sourcePlugin -or ([xml]$sourceOwner.Xml).DocumentElement.GetAttribute('Key') -ne $key))) {
            $action = 'Review'; $note = 'Review the rename, deletion or conflicting owner in source control.'
        } elseif ($existing -and $sourceOwner -and $existing.OuterXml -cne $sourceOwner.Xml) {
            $action = 'Review'; $note = "The source of $targetPlugin has changed since the recorded build. Rebuild before capture."
        } elseif (!$sourceOwner -and $existing -and $existing.GetAttribute('Key') -ne $key) {
            $action = 'Review'; $note = "A different $targetPlugin item already uses $relative."
        } else {
            $note = "Owned by $targetPlugin."
            $pluginTargets[$relative] = [pscustomobject]@{ Plugin = $targetPlugin; Source = $sourceKind; Target = $file; Document = if ($projected) { $xml.OwnerDocument } }
        }
    } elseif ($appHostContent) {
        $action = 'Review'; $note = 'Shipped by AppHost.'
    } elseif ($sourceOwner) {
        if ($sourceOwner.Path -eq $relative -and $sourceOwner.Xml -ceq $xml.OuterXml) { continue }
        if ($Release -and $key -and $sourceOwner.Path -eq $relative -and ($sourceOwner.Assembly -eq 'UmbracoAppHost' -or $sourcePlugin -in $pluginNames) -and
            ([xml]$sourceOwner.Xml).DocumentElement.GetAttribute('Key') -eq $key -and $xml.LocalName -ne 'Empty') {
            $note = 'Project changes to a shared AppHost item. uSync merges both exports at install.'
        } else { $action = 'Review'; $note = "Shipped by $($sourceOwner.Assembly)." }
    } elseif ($relative -in $script:AppBlocksDefinitions) {
        $action = 'Review'; $note = 'Owned by an AppBlocks schema.'
    } elseif ($xml.LocalName -eq 'Empty' -or ($key -and $savedKeys.ContainsKey($key) -and $savedKeys[$key] -ne $relative)) {
        $action = 'Review'; $note = 'Rename or deletion. Review the saved file and its uSync marker together.'
    } elseif ($saved.ContainsKey($relative) -and $key -ne (([xml][IO.File]::ReadAllText($saved[$relative])).DocumentElement.GetAttribute('Key'))) {
        $action = 'Review'; $note = 'The saved and working items have different uSync keys at this path.'
    } elseif (!$saved.ContainsKey($relative) -and $folder -notin $script:SharedDefinitionFolders) {
        if (!$Release -or !$key -or $xml.LocalName -notin 'Content','Media','Element') { continue }
        $note = "Selecting this item for release $Release makes it part of the application's export."
    } elseif ($folder -eq 'Templates') {
        $alias = $xml.GetAttribute('Alias')
        $view = Get-SafePath (Get-SafePath $project 'Views') "$alias.cshtml"
        if (!$alias -or !(Test-Path -LiteralPath $view -PathType Leaf)) {
            $action = 'Review'; $note = "Missing project view Views/$alias.cshtml."
        } elseif ((Get-Command git -ErrorAction SilentlyContinue) -and (git -C $project check-ignore -- "Views/$alias.cshtml" 2>$null)) {
            $action = 'Review'; $note = "Git ignores Views/$alias.cshtml. Include the view in the project and source control."
        } else { $note = "Include Views/$alias.cshtml in the same change." }
    }
    if ($reference -and !$Owner -and !$sourceOwner -and !$saved.ContainsKey($relative) -and $action -eq 'Copy') {
        $action = 'Review'; $note = 'Select -Owner Host or the plugin that owns this new item.'
    }
    $change = if ($saved.ContainsKey($relative)) { 'Modified' } elseif ($sourceOwner) { 'External' } else { 'Added' }
    $changes[$relative] = [pscustomobject]@{ Action = $action; Change = $change; Path = $relative; Note = $note }
}
foreach ($paths in $workingKeys.Values) {
    if ($paths.Count -lt 2) { continue }
    foreach ($relative in $paths) {
        if ($changes.ContainsKey($relative) -and $changes[$relative].Action -eq 'Copy') {
            $changes[$relative].Action = 'Review'
            $changes[$relative].Note = "Multiple working files have the same uSync key: $($paths -join ', ')."
        }
    }
}
foreach ($relative in $saved.Keys) {
    if (!$current.ContainsKey($relative)) {
        $changes[$relative] = [pscustomobject]@{ Action = 'Review'; Change = 'Missing'; Path = $relative; Note = 'Absent from the working export. Confirm the deletion in source control.' }
    }
}
if (!$Path.Count) {
    $changes.Values | Sort-Object Path
    if (!$changes.Count) { Write-Host 'No project export changes.' }
    return
}
# Validate the whole selection before copying. Get-SafePath also rejects linked folders and traversal.
$selected = foreach ($item in ($Path | Select-Object -Unique)) {
    $relative = $item.Replace('\','/')
    if ($matchingPluginFiles.ContainsKey($relative)) { continue }
    if (!$changes.ContainsKey($relative)) {
        if ($saved.ContainsKey($relative) -and $current.ContainsKey($relative) -and
            (Get-TextHash $saved[$relative]) -eq (Get-TextHash $current[$relative])) { continue }
        throw "No eligible change for '$relative'. Run without -Path to see the available files."
    }
    if ($changes[$relative].Action -ne 'Copy') { throw "$relative requires review. $($changes[$relative].Note)" }
    $destination = $pluginTargets[$relative]
    $target = if ($destination) { $destination.Target } else { Get-SafePath $export $relative }
    [pscustomobject]@{ Source = Get-SafePath $working $relative; Target = $target; Change = $changes[$relative]; Owner = $destination }
}
foreach ($file in $selected) {
    if ($PSCmdlet.ShouldProcess($file.Target, 'Copy selected uSync export')) {
        $directory = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file.Target))
        $temporary = Join-Path $directory.FullName ([IO.Path]::GetRandomFileName())
        try {
            if ($file.Owner -and $file.Owner.Document) { $file.Owner.Document.Save($temporary) }
            else { [IO.File]::Copy($file.Source, $temporary) }
            [IO.File]::Move($temporary, $file.Target, $true)
        } finally { [IO.File]::Delete($temporary) }
        if ($file.Owner) {
            if ($releaseName -eq '1.0.0-Current') {
                $mirror = Get-SafePath (Join-Path $PSScriptRoot 'Migrations/1.0.0-Base') ([IO.Path]::GetRelativePath($snapshot,$file.Target))
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($mirror))
                [IO.File]::Copy($file.Target,$mirror,$true)
            }
            & (Join-Path $PSScriptRoot 'build/Update-USyncLedger.ps1') -Plugin $file.Owner.Plugin -Release $releaseName -ItemFiles $file.Target | Out-Host
        }
        $file.Change
    }
}
if ($Release -and $Ledger -and $Path.Count) {
    $captured = @($selected | Where-Object { !$_.Owner -and (Test-Path -LiteralPath $_.Target -PathType Leaf) } | ForEach-Object Target)
    if ($captured.Count -and $PSCmdlet.ShouldProcess($Ledger, 'Register selected release exports')) {
        & (Join-Path $PSScriptRoot 'build/Update-USyncLedger.ps1') -Release $Release -Ledger $Ledger -ItemFiles $captured
    }
}
