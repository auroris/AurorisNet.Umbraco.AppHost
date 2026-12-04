#Requires -Version 7.0
param([string] $BuildOutput = (Join-Path $PSScriptRoot '../src/UmbracoAppHost.Web/bin/Debug/net10.0'))
. (Join-Path $PSScriptRoot SiteTools.ps1)
$capture = Join-Path $PSScriptRoot '../capture-usync.ps1'
$build = (Resolve-Path -LiteralPath $BuildOutput).Path
$root = [IO.Directory]::CreateTempSubdirectory('apphost-capture-').FullName
$project = Join-Path $root project
$instance = Join-Path $root instance
$working = Join-Path $instance uSync
$export = Join-Path $project export
function Put([string] $Folder, [string] $Relative, [string] $Value) {
    $file = Get-SafePath $Folder $Relative
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
    [IO.File]::WriteAllText($file, $Value)
}
function Assert-True($Value, [string] $Message) { if (!$Value) { throw $Message } }
function Set-NativeChildOrder([xml] $Document, [string[]] $Aliases) {
    $structure = $Document.DocumentElement.Structure
    for ($index = 0; $index -lt $Aliases.Count; $index++) {
        $child = $structure.SelectSingleNode("ContentType[text()='$($Aliases[$index])']")
        $child.SetAttribute('SortOrder', [string]$index)
        [void]$structure.AppendChild($child)
    }
}
function Add-ReportChildren([xml] $Document, [string] $Path) {
    $fragment = [xml][IO.File]::ReadAllText((Join-Path $PSScriptRoot "../Migrations/1.0.0-Current/Reports/Relationships/$Path"))
    foreach ($child in $fragment.SelectNodes('ContentType/Structure/ContentType')) {
        [void]$Document.DocumentElement.Structure.AppendChild($Document.ImportNode($child, $true))
    }
}
try {
    # File names can change in the working export. Only keys owned by an installed schema are disposable copies.
    $script:ExportOwners = Get-ExportOwners $build ''
    $copies = Join-Path $root 'copies'
    Put $copies 'ContentTypes/renamed.config' '<ContentType Key="259a78cc-393e-3fef-881d-219c597f14a6" Alias="appText" />'
    Put $copies 'ContentTypes/apptext.config' '<ContentType Key="609af112-6218-4248-b281-ca2f4c3e68c1" Alias="siteText" />'
    $removed = @(Remove-AppBlocksDefinitions $copies)
    Assert-True ($removed.Count -eq 1 -and $removed[0] -eq 'ContentTypes/renamed.config') 'Schema ownership must follow the component key.'
    Assert-True (Test-Path -LiteralPath (Join-Path $copies 'ContentTypes/apptext.config')) 'Removed a site-owned definition.'
    Put $project 'Example.csproj' '<Project />'
    Put $working 'usync.config' '<uSync />'
    Put $export 'Dictionary/old.config' '<Dictionary Alias="Old" />'
    Put $working 'Content/site.config' '<Content Alias="Installer-owned page" />'
    Put $working 'ContentTypes/appactions.config' '<ContentType Alias="Changed AppBlocks definition" />'
    Put $working 'Templates/memo.config' '<Template Key="07fa397e-fd5b-44af-a054-a556f424ccf5" Alias="Memo" />'
    $choice = 'Dictionary/local.config'
    $shared = [xml][IO.File]::ReadAllText((Join-Path $build 'uSync/Dictionary/search.config'))
    $shared.DocumentElement.SetAttribute('Alias', 'Changed shared entry')
    Put $working 'Dictionary/renamed.config' $shared.OuterXml
    $shared.DocumentElement.SetAttribute('Key', [guid]::NewGuid().ToString())
    $shared.DocumentElement.SetAttribute('Alias', 'Local entry')
    Put $working $choice $shared.OuterXml
    Put $instance '.apphost/runtime.json' (@{ projectRoot=$project; hostExport=$export; uSyncRoot=(Join-Path $build uSync) } | ConvertTo-Json)
    $rows = @(& $capture -InstanceRoot $instance)
    foreach ($path in @('Dictionary/old.config','Templates/memo.config','Dictionary/renamed.config','ContentTypes/appactions.config')) {
        Assert-True (($rows | Where-Object Path -eq $path).Action -eq 'Review') "Expected a review item for $path."
    }
    Assert-True ('Content/site.config' -notin $rows.Path) 'Offered an unowned content file.'
    $blocked = $false
    try { & $capture -InstanceRoot $instance -Path @($choice, 'Dictionary/renamed.config') }
    catch { if ($_.Exception.Message -notlike '*requires review*') { throw }; $blocked = $true }
    Assert-True $blocked 'A renamed upstream definition was accepted.'
    Put $project 'Views/Memo.cshtml' '<main>Memo</main>'
    & $capture -InstanceRoot $instance -Path $choice -WhatIf
    Assert-True (!(Test-Path -LiteralPath (Join-Path $export $choice))) 'A preview or rejected selection copied a file.'
    $paths = @($choice, 'Templates/memo.config')
    & $capture -InstanceRoot $instance -Path $paths | Out-Host
    $remaining = @(& $capture -InstanceRoot $instance)
    Assert-True (@(& $capture -InstanceRoot $instance -Path $paths).Count -eq 0) 'Repeating the same selection copied it again.'
    foreach ($path in $paths) {
        Assert-True ((Get-BinaryHash (Join-Path $working $path)) -eq (Get-BinaryHash (Join-Path $export $path))) "Bytes changed for $path."
        Assert-True ($path -notin $remaining.Path) "Already captured file still offered: $path."
    }
    $page = 'Content/owned-page.config'
    Put $working $page '<Content Key="a00db163-3492-419b-8151-589e15bb9505" Alias="Owned page" />'
    $ledger = Join-Path $project 'usync-ledger.jsonl'
    & $capture -InstanceRoot $instance -Path $page -Release RC2 -Ledger $ledger -WhatIf
    Assert-True (!(Test-Path -LiteralPath $ledger)) 'A preview created a release ledger.'
    & $capture -InstanceRoot $instance -Path $page -Release RC2 -Ledger $ledger | Out-Host
    & $capture -InstanceRoot $instance -Path $page -Release RC3 -Ledger $ledger | Out-Host
    $entries = @([IO.File]::ReadAllLines($ledger) | ConvertFrom-Json)
    Assert-True ($entries.Count -eq 1 -and $entries[0].FirstRelease -eq 'RC2' -and $entries[0].Kind -eq 'Content') 'The captured page must keep its first tracked release.'
    Write-Host 'PASS: preview, ownership by key, selection, missing views, installer content, deletions and repeat capture.'
    # Use the reference-site layout in a scratch checkout to exercise authoring without touching the real release.
    $checkout = Join-Path $root 'reference-checkout'
    $reference = Join-Path $checkout 'src/UmbracoAppHost.Web'
    $referenceExport = Join-Path $reference uSync
    $ownedPath = 'Dictionary/search.config'
    $currentRelease = Join-Path $checkout 'Migrations/1.0.0-Current/WebsiteTheme/uSync'
    $baseline = Join-Path $checkout 'Migrations/1.0.0-Base/WebsiteTheme/uSync'
    $plugin = Join-Path $checkout 'plugins/WebsiteTheme/src'
    foreach ($dir in $referenceExport, $plugin, (Join-Path $checkout build), (Join-Path $checkout deployment)) {
        [void][IO.Directory]::CreateDirectory($dir)
    }
    Copy-Item -LiteralPath $capture -Destination $checkout
    foreach ($file in 'SiteTools.ps1','Read-ExportOwners.ps1') { Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination (Join-Path $checkout deployment) }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot '../build/Update-USyncLedger.ps1') -Destination (Join-Path $checkout build)
    Put $reference 'Example.csproj' '<Project />'
    Put $plugin 'AppHost.WebsiteTheme.csproj' '<Project />'
    Put $checkout 'Migrations/usync-ledger.jsonl' ''
    Put $plugin 'usync-ledger.jsonl' ''
    $xml = [xml][IO.File]::ReadAllText((Join-Path $build "uSync/$ownedPath"))
    Put $currentRelease $ownedPath $xml.OuterXml
    Put $baseline $ownedPath $xml.OuterXml
    $xml.DocumentElement.Translations.Translation[0].InnerText = 'Updated by the theme'
    $instance = Join-Path $root 'plugin-instance'
    $working = Join-Path $instance 'uSync'
    Put $working 'usync.config' '<uSync />'
    Put $working $ownedPath $xml.OuterXml
    Put $instance '.apphost/runtime.json' (@{ projectRoot=$reference; hostExport=$referenceExport; uSyncRoot=(Join-Path $build uSync) } | ConvertTo-Json)
    $pluginCapture = Join-Path $checkout 'capture-usync.ps1'
    & $pluginCapture -InstanceRoot $instance -Path $ownedPath -WhatIf
    Assert-True ([IO.File]::ReadAllText((Join-Path $currentRelease $ownedPath)) -notmatch 'Updated by the theme') 'A preview wrote the plugin release.'
    & $pluginCapture -InstanceRoot $instance -Path $ownedPath | Out-Host
    Assert-True (!(Test-Path -LiteralPath (Join-Path $referenceExport $ownedPath))) 'A plugin item was captured into the host export.'
    Assert-True ((Get-BinaryHash (Join-Path $currentRelease $ownedPath)) -eq (Get-BinaryHash (Join-Path $working $ownedPath))) 'The owner did not receive its edit.'
    Assert-True ((Get-BinaryHash (Join-Path $baseline $ownedPath)) -eq (Get-BinaryHash (Join-Path $currentRelease $ownedPath))) 'The two pre-release snapshots diverged.'
    $newPath = 'Dictionary/new-theme-item.config'
    $xml.DocumentElement.SetAttribute('Key',[guid]::NewGuid().ToString())
    $xml.DocumentElement.SetAttribute('Alias','new-theme-item')
    Put $working $newPath $xml.OuterXml
    $rows = @(& $pluginCapture -InstanceRoot $instance)
    Assert-True (($rows | Where-Object Path -eq $newPath).Action -eq 'Review') 'A new project item had no explicit owner.'
    & $pluginCapture -InstanceRoot $instance -Path $newPath -Owner WebsiteTheme | Out-Host
    Assert-True (([IO.File]::ReadAllText((Join-Path $plugin 'usync-ledger.jsonl'))) -match 'new-theme-item') 'The plugin ledger did not register its new item.'
    Assert-True (@(& $pluginCapture -InstanceRoot $instance -Path $newPath -Owner WebsiteTheme).Count -eq 0) 'A second capture rewrote a plugin item.'
    $pagePath = 'ContentTypes/webpage.config'
    $pages = Join-Path $checkout 'Migrations/1.0.0-Current/Pages/uSync'
    $page = [xml][IO.File]::ReadAllText((Join-Path $build "uSync/$pagePath"))
    $pagePlugin = Join-Path $checkout 'plugins/Pages/src'
    Put $pagePlugin 'AppHost.Pages.csproj' '<Project />'
    Put $pagePlugin 'usync-ledger.jsonl' ''
    $gridPath = 'DataTypes/WebsiteBlocks.config'
    $grid = [xml][IO.File]::ReadAllText((Join-Path $build "uSync/$gridPath"))
    Put $pages $gridPath $grid.OuterXml
    $statePath = Join-Path $instance '.apphost/runtime.json'
    $captureState = Read-JsonFile $statePath
    $captureState.gridAllowances = @(@{ DataType = 'Website: Page blocks'; ElementType = 'appReport' })
    $captureState | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $statePath
    $gridJson = $grid.DocumentElement.Config | ConvertFrom-Json -AsHashtable
    $reportKey = '9c1967ea-a547-54e4-524c-02ac6c281a06'
    Assert-True ($reportKey -notin $gridJson.blocks.contentElementTypeKey) 'The standalone Pages grid contains a Reports contribution.'
    $gridJson.blocks += @{ contentElementTypeKey = $reportKey; label = 'Interactive Report'; allowAtRoot = $true }
    $grid.DocumentElement.SelectSingleNode('Config').InnerText = ConvertTo-Json $gridJson -Depth 100
    Put $working $gridPath $grid.OuterXml
    Assert-True (@(& $pluginCapture -InstanceRoot $instance -Path $gridPath -Owner Pages).Count -eq 0) 'A runtime grid contribution was offered as a Pages edit.'
    $gridJson.blocks[0].label = 'Edited in the backoffice'
    $grid.DocumentElement.SelectSingleNode('Config').InnerText = ConvertTo-Json $gridJson -Depth 100
    Put $working $gridPath $grid.OuterXml
    & $pluginCapture -InstanceRoot $instance -Path $gridPath -Owner Pages | Out-Host
    $capturedGrid = ([xml][IO.File]::ReadAllText((Join-Path $pages $gridPath))).DocumentElement.Config | ConvertFrom-Json -AsHashtable
    Assert-True ($reportKey -notin $capturedGrid.blocks.contentElementTypeKey -and $capturedGrid.blocks[0].label -eq 'Edited in the backoffice') 'Capture must preserve Pages edits without installing optional report blocks.'
    Put $pages $pagePath $page.OuterXml
    $fragment = [xml][IO.File]::ReadAllText((Join-Path $PSScriptRoot "../Migrations/1.0.0-Current/Authentication/Relationships/$pagePath"))
    [void]$page.DocumentElement.Info.AllowedTemplates.AppendChild($page.ImportNode($fragment.SelectSingleNode('//Template'), $true))
    Add-ReportChildren $page $pagePath
    Set-NativeChildOrder $page @('appHostWebsite', 'webPage', 'reportPage', 'paperReport')
    $page.DocumentElement.Info.Description = 'Revised by Pages'
    Put $working $pagePath $page.OuterXml
    & $pluginCapture -InstanceRoot $instance -Path $pagePath -Owner Pages | Out-Host
    $captured = [xml][IO.File]::ReadAllText((Join-Path $pages $pagePath))
    Assert-True ($captured.DocumentElement.Info.Description -eq 'Revised by Pages') 'The page owner lost its change during capture.'
    Assert-True (!$captured.SelectSingleNode('//Template[text()="SiteSignIn"]')) 'Capture copied an Authentication relationship back into Pages.'
    Assert-True (($captured.SelectNodes('//Structure/ContentType').InnerText -join ',') -eq 'appHostWebsite,webPage') 'Capture copied a Reports relationship back into Pages.'

    $websitePath = 'ContentTypes/apphostwebsite.config'
    $ownerXml = ([xml][IO.File]::ReadAllText((Join-Path $build "uSync/$websitePath"))).DocumentElement.OuterXml
    foreach ($reports in $true, $false) {
        Put $pages $websitePath $ownerXml
        $website = [xml]$ownerXml
        if ($reports) {
            Add-ReportChildren $website $websitePath
            Set-NativeChildOrder $website @('reportPage', 'appHostWebsite', 'webPage', 'paperReport')
        } else {
            Set-NativeChildOrder $website @('appHostWebsite', 'webPage')
        }
        Put $working $websitePath $website.OuterXml
        $rows = @(& $pluginCapture -InstanceRoot $instance)
        Assert-True ($websitePath -notin $rows.Path) "Native renumbering alone was offered as an owner edit (Reports=$reports)."
        $website.DocumentElement.Info.Description = 'Website edited by Pages'
        Put $working $websitePath $website.OuterXml
        & $pluginCapture -InstanceRoot $instance -Path $websitePath -Owner Pages | Out-Host
        $captured = [xml][IO.File]::ReadAllText((Join-Path $pages $websitePath))
        Assert-True ($captured.DocumentElement.Info.Description -eq 'Website edited by Pages') 'The website owner lost its edit.'
        Assert-True (($captured.SelectNodes('//Structure/ContentType').SortOrder -join ',') -eq '5,6') "Sparse owner positions changed (Reports=$reports)."
        Assert-True (@(& $pluginCapture -InstanceRoot $instance -Path $websitePath -Owner Pages).Count -eq 0) 'Repeat native capture rewrote the owner.'
    }
    Put $pages $websitePath $ownerXml
    $website = [xml]$ownerXml
    Add-ReportChildren $website $websitePath
    Set-NativeChildOrder $website @('appHostWebsite', 'reportPage', 'webPage', 'paperReport')
    Put $working $websitePath $website.OuterXml
    $row = @(& $pluginCapture -InstanceRoot $instance) | Where-Object Path -eq $websitePath
    Assert-True ($row.Action -eq 'Review' -and $row.Note -like '*Reports*') 'A reordered contributed child escaped review.'

    $website = [xml]$ownerXml
    Add-ReportChildren $website $websitePath
    $website.SelectSingleNode('//Structure/ContentType[text()="appHostWebsite"]').SetAttribute('SortOrder', '0')
    Put $working $websitePath $website.OuterXml
    $row = @(& $pluginCapture -InstanceRoot $instance) | Where-Object Path -eq $websitePath
    Assert-True ($row.Action -eq 'Review' -and $row.Note -like '*Reports*') 'Moving an owner child across a sparse contribution escaped review.'

    $website = [xml]$ownerXml
    Add-ReportChildren $website $websitePath
    $custom = $website.CreateElement('ContentType')
    $custom.SetAttribute('Key', [guid]::NewGuid().ToString())
    $custom.SetAttribute('SortOrder', '15')
    $custom.InnerText = 'customPage'
    [void]$website.DocumentElement.Structure.AppendChild($custom)
    Put $working $websitePath $website.OuterXml
    & $pluginCapture -InstanceRoot $instance -Path $websitePath -Owner Pages | Out-Host
    $captured = [xml][IO.File]::ReadAllText((Join-Path $pages $websitePath))
    Assert-True (($captured.SelectNodes('//Structure/ContentType').SortOrder -join ',') -eq '5,6,15') 'A new owner child lost its position.'
    Write-Host 'PASS: reference capture routes edits and new items to their owner and preserves both release snapshots.'
    Write-Host 'PASS: native child order round trips with optional Reports and actual relationship edits require review.'
} finally {
    if ([IO.Path]::GetDirectoryName($root) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        [IO.Path]::GetFileName($root) -like 'apphost-capture-*') { Remove-Item -LiteralPath $root -Recurse -Force }
}
