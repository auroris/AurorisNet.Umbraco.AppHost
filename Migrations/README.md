# Release migrations

The first release has two complete installers. At 1.0.0, `1.0.0-Base` and `1.0.0-Current` must contain identical files. Freeze Base when 1.0.0 ships and tag the AppHost release. To reproduce its bundled migrations locally, check out that tag and the AppBlocks commit recorded in the release job summary.

For each release after 1.0.0, follow these steps.

1. Rename the single `*-Current` folder to the new version and update its clean installer.
2. Add a `<from>-<to>` folder for the change to an installed site. Use the same component and dialect paths for its SQL. For a release with no installation changes, add a short README to the transition folder so Git retains it. Keep previously shipped transition folders unchanged.
3. Install Current on an empty site. Separately, start the previous release, add representative user data, upgrade it and restart it. Compare the release-owned schema, starting data and definitions reached by both routes. Verify that existing records and editor drafts survive. Check the frozen folders against the previous release tag.

The host snapshot contains its uSync export, people-picker definition and sample installer. The build exposes the export at `uSync/` for downstream sites and deployment tools. When a start finds that the shipped exports or ledgers changed, it reinstalls Umbraco and keeps the site's own exports. Edits to shipped items are replaced, so capture them first.

When the library's Current snapshot ships a new uSync item, run `./build/Update-USyncLedger.ps1 -Release <release>` and commit the new entries in `Migrations/usync-ledger.jsonl`. The library embeds this ledger alongside its export. It keeps each item's kind, key, original alias and first tracked release, including entries for items that were later retired. For a language, the alias field holds its ISO code. The first tracked snapshot is `1.0.0-Current`, the release candidate being finalized after RC1.

The sample database uses `Sample/Schema/<dialect>/` within a snapshot or transition. AppBlocks installs its own attachment tables and reconciles its component definitions during Umbraco startup. AppHost tracks its own release inputs. After packing, run `Migrations/Tests/Test-PackageInstall.ps1 <AppHost.nupkg>` to verify first boot with an empty database and package cache. Use the MSBuild property `InstallSnapshot=1.0.0-Base` to exercise the original installer.

Each release snapshot has a directory for each participating plugin. `uSync/usync.config` is the core marker. A plugin ships its definitions in `<Plugin>/uSync` and its AppBlocks installer definitions in `<Plugin>/Schema`. Capture a changed item with `capture-usync.ps1`. Give a new item an explicit `-Owner`. Update a plugin’s cumulative ledger with `build/Update-USyncLedger.ps1 -Plugin <name>`. Keep retired keys in the owning ledger. `Migrations/usync-ledger.jsonl` retains the historical core keys that have no active owner.

Pages and Reports each own a plain text control in their backoffice data type folder. Existing property keys are retained when their controls change. Both plugins install their properties with optional native data types disabled.

Hosts publishing Umbraco Member models need three native data types. Umbraco 18.3.2 builds the Member properties for email, username and comments using Textstring (ID -88), account status using Checkbox (ID -49), and dates using Label DateTime (ID -94). With `InstallDefaultData:DataTypes:InstallData=None`, development-mode ModelsBuilder reports a missing -88 when it builds a Member model. Umbraco resolves those properties by their reserved numeric IDs. Set `Umbraco:CMS:InstallDefaultData:DataTypes:InstallData` to `Values` and include these GUIDs in its `Values` array for a reduced Member-enabled installation.

| Native data type | Value |
| --- | --- |
| Textstring | `0cc0eba1-9960-42c9-bf9b-60e150b429ae` |
| Checkbox | `92897bc6-a5f3-4ffe-ae27-f2e7e33dda49` |
| Label DateTime | `0e9794eb-f9b5-4f20-a788-93acd233a7e4` |

AppHost composes the exports for a fresh installation. Application database upgrades continue to use their transition folders.
