# Developing

Building requires the .NET 10 SDK, PowerShell 7, and Node.js 20.19 or later in 20.x, 22.13 or later in 22.x, or 24 or later. The normal build restores the package versions in Directory.Packages.props. To co-edit a dependency, clone it beside AppHost and enable its switch in an untracked Directory.Build.user.props.

| Sibling checkout | Folder property | Opt-in source switch |
|---|---|---|
| `../AurorisNet.Umbraco.AppBlocks` | `AppBlocksRoot` | `UseAppBlocksSource` |
| `../AurorisNet.Umbraco.ApplicationVirtualPathFix` | `ApplicationVirtualPathFixRoot` | `UseApplicationVirtualPathFixSource` |
| `../AurorisNet.Umbraco.CultureFallback` | `CultureFallbackRoot` | `UseCultureFallbackSource` |
| `../AurorisNet.Umbraco.DisableTelemetry` | `DisableTelemetryRoot` | `UseDisableTelemetrySource` |
| `../AurorisNet.Umbraco.BreakGlass` | `BreakGlassRoot` | `UseBreakGlassSource` |
| `../AurorisNet.Umbraco.IdentityServer.SSO` | `IdentityServerSsoRoot` | `UseIdentityServerSsoSource` |
| `../AurorisNet.Umbraco.IdentityServer.Directory` | `IdentityServerDirectoryRoot` | `UseIdentityServerDirectorySource` |
| `../AurorisNet.IdentityServer` | `IdentityServerRoot` | `UseIdentityServerSource` |

A command-line MSBuild property also selects the source dependency for that invocation, for example `-p:UseAppBlocksSource=true`. Every retained AppBlocks feature is an ordinary project or NuGet reference in UmbracoAppHost.csproj.

Read the [design decisions](design-blocks-and-data-sources.md#decisions) before changing what the back office may do or what an upgrade replaces. What they describe is intended.

## Build, test, and pack

The reference site uses the host assembly, which includes its seven feature composers. Core owns the reinstall implementation and SQL script. Its integration tests run in the separate reinstall project. See [Plugin contracts](plugins.md).

```powershell
./build/Build-Frontends.ps1
dotnet build UmbracoAppHost.slnx
dotnet test --project tests/UmbracoAppHost.Tests/UmbracoAppHost.Tests.csproj
dotnet test --project tests/UmbracoAppHost.Reinstall.Tests/UmbracoAppHost.Reinstall.Tests.csproj
./tests/test-parallel.ps1                    # Multi-process run (add -RecordTimings to update timings)
./tests/test-changed.ps1 -Base origin/main -Site
./tests/test-frontend.ps1 -Plugin WebsiteTheme
./tests/test-plugin-contracts.ps1

# Pack against the pinned dependencies.
dotnet pack src/UmbracoAppHost/UmbracoAppHost.csproj -c Release -o artifacts/packages
dotnet pack tests/UmbracoAppHost.Testing/UmbracoAppHost.Testing.csproj -c Release -o artifacts/packages
dotnet pack ../AurorisNet.Umbraco.CultureFallback/src/AurorisNet.Umbraco.CultureFallback.csproj -c Release -o artifacts/packages
./Migrations/Tests/Test-PackageInstall.ps1 (Get-Item artifacts/packages/AurorisNet.Umbraco.AppHost.[0-9]*.nupkg).FullName
```

CI also runs the browser tests in `tests/ui`, in the runner's Edge, except the two-site test below. To run them yourself, build both themes and `src/UmbracoAppHost.Web`, then run `npm ci --prefix tests/ui` and `node --test "tests/ui/*.browser.test.mjs"`. They exercise keyboard, pointer, CSP and JavaScript-disabled navigation, the grid's layout and the People picker. Set `BROWSER_PATH` to a Chromium or Edge when Playwright's own browser is not installed.

Aim for at most 20 minutes of tests. A longer run means that something is wrong, so find the cause before raising a limit. Umbraco's background work competing for SQLite is one; holding it back in the test sites is a good fix.

Local-only checks:

- `node --test tests/ui/site-cookie-isolation.browser.test.mjs` — two installations behind one HTTPS origin keep independent backoffice sessions. Needs PowerShell 7 and the built reference site.
- `deployment/test-sites.ps1` — publish, create two sites, update one, rehearse a second release.
- `deployment/test-downstream.ps1` — test a downstream consumer project update.
- `deployment/test-capture-usync.ps1` — verify export selection and ownership using the built reference site.
- `tests/UmbracoAppHost.ProviderTests` — PostgreSQL/Oracle tests via `UMBRACOAPPHOST_TEST_POSTGRES`, `UMBRACOAPPHOST_TEST_ORACLE`, or `UMBRACOAPPHOST_TEST_ORACLE11G`.

## Releases

CI and release dry runs build CultureFallback from the sibling checkout and install it from a temporary feed. A maintainer can publish CultureFallback to NuGet through its own Release workflow. A real AppHost release builds and installs against the pinned dependency on NuGet before publishing `AurorisNet.Umbraco.AppHost` and `AurorisNet.Umbraco.AppHost.Testing` under one version. See the [CultureFallback repository](https://github.com/auroris/AurorisNet.Umbraco.CultureFallback) and the shared [release guide](https://github.com/auroris/AurorisNet.Build/blob/main/docs/releasing.md).
