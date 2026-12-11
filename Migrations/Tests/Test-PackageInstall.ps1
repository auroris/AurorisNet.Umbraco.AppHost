param([Parameter(Mandatory)][string] $Package, [string] $DependencyFeed)
$ErrorActionPreference = 'Stop'
$packageFile = Get-Item -LiteralPath $Package

$version = $packageFile.Name -replace '^AurorisNet\.Umbraco\.AppHost\.(?=\d)|\.nupkg$'
$scratch = [IO.Directory]::CreateTempSubdirectory('ah-').FullName

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE." }
}

Push-Location -LiteralPath $scratch
try {
    $null = New-Item -ItemType Directory -Path blocked
    # Pin each local package to the feed that actually supplied it. The blocked source catches self-dependencies.
    $sources = @()
    $mappings = @()
    $assigned = @{}
    $bundled = @(Get-ChildItem "$PSScriptRoot/../../plugins/*/src/*Plugin.cs" | ForEach-Object { "AurorisNet.Umbraco.AppHost." + $_.Directory.Parent.Name })
    foreach ($dir in @($packageFile.DirectoryName, $DependencyFeed | Where-Object { $_ } | Select-Object -Unique)) {
        $dir = (Resolve-Path -LiteralPath $dir).Path
        $id = 'local' + $sources.Count
        $sources += '<add key="' + $id + '" value="' + [Security.SecurityElement]::Escape($dir) + '" />'
        $patterns = foreach ($entry in Get-ChildItem -LiteralPath $dir -File -Filter '*.nupkg') {
            $zip = [IO.Compression.ZipFile]::OpenRead($entry.FullName)
            try {
                $spec = @($zip.Entries | Where-Object FullName -like '*.nuspec')[0]
                $reader = [IO.StreamReader]::new($spec.Open())
                try { $name = ([xml]$reader.ReadToEnd()).package.metadata.id } finally { $reader.Dispose() }
            } finally { $zip.Dispose() }
            if ($name -in $bundled -or $assigned.ContainsKey($name)) { continue }
            $assigned[$name] = $true
            '<package pattern="' + [Security.SecurityElement]::Escape($name) + '" />'
        }
        if ($patterns) { $mappings += '<packageSource key="' + $id + '">' + ($patterns -join '') + '</packageSource>' }
    }
    foreach ($candidate in ($env:RestoreAdditionalProjectSources -split ';' | Where-Object { $_ })) {
        $id = 'candidate' + $sources.Count
        $sources += '<add key="' + $id + '" value="' + [Security.SecurityElement]::Escape($candidate) + '" />'
        $mappings += '<packageSource key="' + $id + '"><package pattern="*" /></packageSource>'
    }
    $blocked = $bundled | ForEach-Object { '<package pattern="' + $_ + '" />' }
    @"
<configuration>
  <packageSources><clear />$($sources -join '')
    <add key="blocked" value="blocked" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
  <packageSourceMapping><clear />$($mappings -join '')
    <packageSource key="blocked">$($blocked -join '')</packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource></packageSourceMapping>
</configuration>
"@ | Set-Content NuGet.Config

    foreach ($name in 'Site', 'WithoutSelectedPlugins', 'WithoutPreviewPlugin', 'WithoutPagesAndReports', 'Helpers') {
        $null = New-Item -ItemType Directory -Path $name
        $id = if ($name -ne 'Helpers') { 'AurorisNet.Umbraco.AppHost' } else { 'AurorisNet.Umbraco.AppHost.Testing' }
        $project = "$name/$name.csproj"
        $define = switch ($name) {
            'WithoutSelectedPlugins' { 'WITHOUT_SELECTED_PLUGINS' }
            'WithoutPreviewPlugin' { 'WITHOUT_PREVIEW_PLUGIN' }
            'WithoutPagesAndReports' { 'WITHOUT_PAGES_AND_REPORTS' }
        }
        @"
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <DefineConstants>$define</DefineConstants>
    <CompressionEnabled>false</CompressionEnabled>
  </PropertyGroup>
  <ItemGroup><PackageReference Include="$id" Version="[$version]" /></ItemGroup>
</Project>
"@ | Set-Content $project
        if ($name -ne 'Helpers') {
            Copy-Item "$PSScriptRoot/PackageSite/Program.cs" $name
            $null = New-Item -ItemType Directory -Path "$name/AppBlocks/Code" -Force
            '#error AppBlocks runtime scripts must be excluded from the site build.' | Set-Content "$name/AppBlocks/Code/Probe.cs"
        } else {
            'Console.WriteLine(typeof(UmbracoAppHost.Testing.TestSite)); Console.WriteLine(typeof(AurorisNet.AppBlocks.Testing.TestSiteException));' | Set-Content "$name/Program.cs"
        }
        # Reused MSBuild nodes can keep Umbraco task DLLs in this temporary cache locked on Windows.
        Invoke-DotNet restore $project --disable-build-servers --packages "$scratch/packages" --configfile NuGet.Config
        $assets = Get-Content -Raw "$name/obj/project.assets.json" | ConvertFrom-Json -AsHashtable
        if (!($assets.libraries.Keys -like 'AurorisNet.Umbraco.AppBlocks/*') -or @($assets.libraries.Keys | Where-Object { $_.Split('/')[0] -in $bundled }).Count -or $assets.libraries.Values.type -contains 'project') {
            throw "The $name consumer restored a bundled component or a project reference."
        }
        $output = "$scratch/out-$name"
        Invoke-DotNet publish $project -c Release --no-restore --disable-build-servers -o $output
        Push-Location -LiteralPath $output
        try { Invoke-DotNet "$name.dll" } finally { Pop-Location }
    }
    Write-Host 'Verified the full package, the reduced plugin combinations and the testing package.'
} finally {
    Pop-Location
    if ((Split-Path $scratch -Parent) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath())) {
        Remove-Item -Recurse -Force -LiteralPath $scratch
    }
}
