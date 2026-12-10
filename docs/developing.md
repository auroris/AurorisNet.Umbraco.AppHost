# Developing

Building requires the .NET 10 SDK, PowerShell 7, and Node.js 20.19 or later in 20.x, 22.13 or later in 22.x, or 24 or later. Clone the following repositories beside AppHost.

| Sibling checkout | Folder property | Source switch (default `true`) |
|---|---|---|
| `../AurorisNet.Umbraco.AppBlocks` | `AppBlocksRoot` | Always built from source |
| `../AurorisNet.Umbraco.ApplicationVirtualPathFix` | `ApplicationVirtualPathFixRoot` | `UseApplicationVirtualPathFixSource` |
| `../AurorisNet.Umbraco.CultureFallback` | `CultureFallbackRoot` | `UseCultureFallbackSource` |
| `../AurorisNet.Umbraco.DisableTelemetry` | `DisableTelemetryRoot` | `UseDisableTelemetrySource` |
| `../AurorisNet.Umbraco.BreakGlass` | `BreakGlassRoot` | `UseBreakGlassSource` |
| `../AurorisNet.Umbraco.IdentityServer.SSO` | `IdentityServerSsoRoot` | `UseIdentityServerSsoSource` |
| `../AurorisNet.Umbraco.IdentityServer.Directory` | `IdentityServerDirectoryRoot` | `UseIdentityServerDirectorySource` |
| `../AurorisNet.IdentityServer` | `IdentityServerRoot` | `UseIdentityServerSource` (defaults to `UseIdentityServerDirectorySource` for PeoplePicker) |

Pass `-p:UseBreakGlassSource=false` (etc.) to use the NuGet versions listed in `Directory.Packages.props` instead. The build verifies that `AppBlocks` uses the same `Microsoft.Data.Sqlite` and `Microsoft.Extensions.FileProviders.Embedded` versions as AppHost.

To bundle or drop an AppBlocks project, edit its `BundledProject` (or `AppBlocksPackProject`) item in `src/UmbracoAppHost/UmbracoAppHost.csproj`. The tests and `Migrations/Tests/Test-Package.ps1` read that list and check every bundled project with a `Schema` folder. The reference site must reference the project. The release fingerprint covers host-owned definitions only, so bundling an AppBlocks project leaves the values in `FoundationFingerprintTests` unchanged.

## Build, test, and pack

The reference site composes the seven AppHost plugins. Each plugin project builds against core and declares its own dependencies. Core owns the reinstall implementation and SQL script. Its integration tests run in the separate reinstall project. See [Plugin contracts](plugins.md).

```powershell
dotnet build UmbracoAppHost.slnx
dotnet test --project tests/UmbracoAppHost.Tests/UmbracoAppHost.Tests.csproj
dotnet test --project tests/UmbracoAppHost.Reinstall.Tests/UmbracoAppHost.Reinstall.Tests.csproj
./tests/test-parallel.ps1                    # Multi-process run (add -RecordTimings to update timings)
./tests/test-changed.ps1 -Base origin/main -Site
./tests/test-frontend.ps1 -Plugin WebsiteTheme
./tests/test-plugin-contracts.ps1

# Use the same published dependencies as release CI.
$env:UseBreakGlassSource = 'false'
$env:UseIdentityServerSsoSource = 'false'
$env:UseIdentityServerDirectorySource = 'false'
$env:UseApplicationVirtualPathFixSource = 'false'
dotnet pack src/UmbracoAppHost/UmbracoAppHost.csproj -c Release -o artifacts/packages
dotnet pack tests/UmbracoAppHost.Testing/UmbracoAppHost.Testing.csproj -c Release -o artifacts/packages
dotnet pack ../AurorisNet.Umbraco.CultureFallback/src/AurorisNet.Umbraco.CultureFallback.csproj -c Release -o artifacts/packages
./Migrations/Tests/Test-PackageInstall.ps1 (Get-Item artifacts/packages/AurorisNet.Umbraco.AppHost.[0-9]*.nupkg).FullName
```

Local-only checks:

- After building both themes, run `npm ci --prefix tests/ui` and `node --test tests/ui/application-menu.browser.test.mjs tests/ui/website-menu.browser.test.mjs` to exercise keyboard, pointer, CSP and JavaScript-disabled navigation in Chromium.
- `deployment/test-sites.ps1` — publish, create two sites, update one, rehearse a second release.
- `deployment/test-downstream.ps1` — test a downstream consumer project update.
- `deployment/test-capture-usync.ps1` — verify export selection and ownership using the built reference site.
- `tests/UmbracoAppHost.ProviderTests` — PostgreSQL/Oracle tests via `UMBRACOAPPHOST_TEST_POSTGRES`, `UMBRACOAPPHOST_TEST_ORACLE`, or `UMBRACOAPPHOST_TEST_ORACLE11G`.

## Releases

CI and release dry runs build CultureFallback from the sibling checkout and install it from a temporary feed. A maintainer can publish CultureFallback to NuGet through its own Release workflow. A real AppHost release builds and installs against the pinned dependency on NuGet before publishing `AurorisNet.Umbraco.AppHost` and `AurorisNet.Umbraco.AppHost.Testing` under one version. See the [CultureFallback repository](https://github.com/auroris/AurorisNet.Umbraco.CultureFallback) and the shared [release guide](https://github.com/auroris/AurorisNet.Build/blob/main/docs/releasing.md).
