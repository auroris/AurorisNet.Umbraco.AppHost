# App Host Testing

Boots an [App Host](https://github.com/auroris/AurorisNet.Umbraco.AppHost) site in-process on Kestrel at a free loopback port with a fresh SQLite database, signs in members and backoffice users, and exposes the `AppBlocks.Testing` HTTP clients (`Forms`, `Attachments`, `Tabular`, `Reports`, `DownloadPaperReportAsync`). Framework-agnostic (throws `TestSiteException`).

## Install

Match the version of `AurorisNet.Umbraco.AppHost` referenced by your host project, and add `public partial class Program { }` to the host's `Program.cs`:

```xml
<ItemGroup>
  <PackageReference Include="AurorisNet.Umbraco.AppHost.Testing" Version="1.0.0-alpha.1" />
  <ProjectReference Include="..\MyHost\MyHost.csproj" />
  <Using Include="UmbracoAppHost.Testing" />
  <Using Include="AurorisNet.AppBlocks.Testing" />
</ItemGroup>
```

```csharp
await using var site = await TestSite.StartAsync(new TestSiteOptions { Application = typeof(Program).Assembly });
var member = site.CreateMember("pilot", "pilot@example.invalid", "Test pilot");
using var browser = await site.SignInMemberAsync(member);

var form = site.Forms(browser, pageKey, formKey);
await form.LoadAsync();
var saved = await form.CreateAsync(new { customer = "Test order" });
```

## Key notes

- **One site per process:** Put test classes that call `StartAsync` in a single non-parallel collection.
- **Shared install snapshots:** Installs are cached per unique `TestSiteOptions.Settings`. Put runtime-only overrides in `TestSiteOptions.StartSettings` to reuse the cached install; set `UseInstallSnapshot = false` if `ConfigureBuilder` affects first-boot imports.
- **Host project discovery:** Walks up from the test output directory to `<AssemblyName>.csproj` (override via `TestSiteOptions.ProjectFolder`) to load `appsettings*.json`, uSync exports, and `Views/`. Avoid hardcoded `Urls`/`Kestrel:Endpoints` in test settings.
- **Quiet background jobs:** Umbraco's distributed jobs, cache sync and server registration wait an hour, so they do not write to SQLite while a test does. Set `Umbraco:CMS:DistributedJobs:Delay`, `Umbraco:CMS:Global:DatabaseServerMessenger:TimeBetweenSyncOperations` or `Umbraco:CMS:Global:DatabaseServerRegistrar:WaitTimeBetweenCalls` in `TestSiteOptions.Settings` for a test that needs one of them sooner. Search indexes are not updated either; set `TestSiteOptions.UpdateSearchIndexes` for a test that searches.
- **Logs & non-xUnit runners:** Full logs write to `data/logs` in the instance (set `TestSiteOptions.Settings[TestSite.ConsoleLogLevelSetting]` for console output). For runners other than xUnit, exclude their assembly prefix at index `10+` in `Umbraco:CMS:TypeFinder:AdditionalAssemblyExclusionEntries:10`.

See [Test a host](https://github.com/auroris/AurorisNet.Umbraco.AppHost/blob/main/docs/getting-started.md#test-a-host) and [MIT License](https://github.com/auroris/AurorisNet.Umbraco.AppHost/blob/main/LICENSE).

## Account helpers

`TestSite` takes the member type for `CreateMember` from SSO's `AccountsSettings.MemberTypeAlias`. When you omit the scheme from `LinkWindowsIdentity`, it uses `IdentityServerSettings.MemberScheme`, including when the site's provider is disabled. Both helpers honor options configured in code. Pass a scheme explicitly to create a link for another provider.

`AdminUserName` is the username requested through the effective BreakGlass options, or the installed Umbraco administrator's username when no rename was requested. Setting `WaitForAdministratorRename` to `false` returns the requested username immediately. The fixture suppresses the host project's `BreakGlass:AdminPassword` and legacy `UmbracoAppHost:AdminPassword` so the unattended installation can use `TestSiteOptions.AdminPassword`. The site's own settings can override these values.

The testing package references BreakGlass and SSO directly for these public helpers. Umbraco's member type service reports the CMS default, its authentication services report registered schemes, and its user service reports the name already stored in the database. The packages' typed options also cover a pending rename, a disabled provider, and programmatic settings on a host that uses either package independently.
