# Umbraco updates

An Umbraco release normally reaches a site through the packages: each library is tested with it, then AppHost, then the
site takes AppHost's next release. That takes days, and one failing test on the way stops it. A security release does
not have to wait for that.

## Take an Umbraco patch at once

A site project can raise Umbraco itself. It is the same change that the next AppHost release brings, so nothing has to be undone later.

1. In the site's project, name the release that Umbraco announced. A direct reference wins over the version that AppHost asks for.

   ```xml
   <PackageReference Include="Umbraco.Cms" Version="18.3.3" />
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

Stay within the same minor version, such as 18.3.1 to 18.3.3. A new minor version can change what AppHost and uSync rely on, so wait for
the packages or test it as you would test a release.

## Hear about a release

Umbraco announces security releases on its blog, usually some days ahead. GitHub's **Watch → Custom → Releases and security alerts** on
`umbraco/Umbraco-CMS` sends a mail for each.
