# Umbraco updates

An Umbraco release normally reaches a site through the packages: each library is tested with it, then AppHost, then the
site takes AppHost's next release. That takes days, and one failing test on the way stops it. A security release does
not have to wait for that.

## Take an Umbraco patch at once

A site project can raise Umbraco itself. It is the same change that the next AppHost release brings, so nothing has to be undone later.

1. In the site's project, name the release that Umbraco announced. A direct reference wins over the version that AppHost asks for.

   ```xml
   <PackageReference Include="Umbraco.Cms" Version="19.0.1" />
   ```

   With central package management the version goes into `Directory.Packages.props`. A project that references
   `Umbraco.Cms.DevelopmentMode.Backoffice` itself needs the same version there.
   When restore stops with `NU1107`, an older companion package still names a highest Umbraco release. Reference the
   package that the message names directly too, at the same version.
2. Restore and check that every `Umbraco.Cms` package shows the new version:

   ```powershell
   dotnet list package --include-transitive | Select-String 'Umbraco.Cms'
   ```
3. Run the site's tests. Then start a copy of the site with its own database, and check the home page, a sign-in and one save in the backoffice.
4. [Back up the site](backup-and-restore.md) and [update it](deployment.md#update-a-site).

Umbraco migrates its own database at the next start when a patch needs it. AppHost reinstalls its definitions only when they
changed, so a patch alone is a short start.

Remove the reference, or its version, once AppHost's own release asks for that version or a later one. Until then a
later AppHost release cannot lower it.

Stay within the same minor version, such as 19.0.0 to 19.0.1. A new minor version can change what AppHost and uSync rely on, so wait for
the packages or test it as you would test a release.

## Upgrading from 18

A site's own project needs these changes. The site's data needs almost none: the first start reinstalls Umbraco from the
site's exports and brings back its accounts, content, drafts and redirects, as [Update a site](deployment.md#update-a-site) describes.

| On 18 | On 19 |
|---|---|
| `<TargetFramework>net10.0` | `net11.0`, with the .NET 11 SDK on the build machine and the .NET 11 Hosting Bundle on the server |
| `Umbraco.Community.UmbNav.Core.*`, `UmbNavItem` | `AurorisNet.Umbraco.Menus`, `MenuItem`. `item.Url()` is `item.Url`, and `item.ItemType` is a `MenuItemType`. Saved menus and the data type stay as they are. |
| The `UmbNav` settings section | Nothing. Delete it. |
| `BlockPreview:BlockGrid:Stylesheet`, and the same for the block list and rich text | `Stylesheets`, an array |
| A media picker, link picker or dropdown that holds one value | An editor of its own: `Umbraco.MediaPicker.Single`, `Umbraco.UrlPicker.Single`, `Umbraco.DropDown.Single`. `Value<MediaWithCrops>()`, `Value<Link>()` and `Value<string>()` read them. |
| `IPreviewService`, `Context.IsInPreview()` | `IPreviewSessionService.IsActive()` |
| A backoffice script that sends a bearer token | The same request without it. The browser sends the sign-in cookie. |
| `TestSite.SignInManagementApiAsync`, `AuthorizeManagementApiAsync` | `TestSite.SignInBackOfficeAsync`, whose client also calls the Management API. The user must exist. |

Check these in the project as well:

- **Templates it overrides.** Compare each with the one AppHost ships, and change the menu types in it.
- **Its own uSync export.** A data type file for a picker or dropdown that leaves `multiple` out was for one value on 18 and is
  for many on 19. AppHost converts the files when it upgrades a site, but a new site takes them as the project has them, so
  change `EditorAlias` in them to the names above.
- **Blocks that pages share.** Umbraco 19 caches a block's values by the block's key alone. Content that code or an export
  creates needs its own block keys on each page and in each language.

- **Member groups.** AppHost on 18 leaves the member groups that an editor chose out of the export, such as who may read a data
  source or see a block. Choose them again after the first start on 19, before visitors can reach the site.

Update a site only when its export coverage health check is clean on 18, and rehearse on a copy of a site that is in use.

## Hear about a release

Umbraco announces security releases on its blog, usually some days ahead. GitHub's **Watch → Custom → Releases and security alerts** on
`umbraco/Umbraco-CMS` sends a mail for each.
