# People picker

The **People picker** (`appPeoplePicker`) appears in the Form fields group of the AppBlocks forms container and the Website page grid when the PeoplePicker plugin is installed. Add it inside a form and bind its identity and name settings to writable text fields. It places a search button beside the name field and opens a separate search window. When the bound name field is hidden, the picker displays the name itself and accepts typed names if manual entry is enabled.

## Configuration and access

The published block configures the search OU (or explicitly permits the whole domain), child-OU recursion, search/returned LDAP attributes, account filters, and optional member/backoffice group allowlists. An empty Search OU with Search entire domain off searches `Directory:UserRoot`. Search checks every string value of the configured search attributes, including when using cached results. Returned attributes and field mappings use the first value.

PeoplePicker uses the `AurorisNet.IdentityServer.Directory` library directly. The Authentication plugin owns the backoffice Directory Accounts integration.

With both group lists empty, signed-in visitors who can access the page and form can search and select people. To grant the same access to visitors who have not signed in, turn on **Allow anonymous access**. It defaults to off. When either list contains groups, visitors must belong to an allowed member or backoffice group. Group membership works without a linked Windows SID.

- **Attribute mapping:** one `attribute=formField` pair per line. Each picker owns distinct writable text fields. Optional `mappedField=readOnlyMirrorField` allows manual fallback when the directory returns no value (the form resource must load the mirror with the directory value). Compact-uppercase fields strip whitespace and uppercase input; manual entry can be disabled per picker.
- **Show a Use my details button:** adds a button after the search button that selects the signed-in visitor's own directory entry, found by the SID their sign-in carries, as choosing it in the search window would. A visitor with no SID, or one outside the picker's scope, is told their account is not available in this picker. The button shows only while the picker can be used.
- **Prefill editable fields:** e.g. `mail=contactEmail` fills the address on selection, clears it if the selected person has no directory email, and saves requester edits.

## Endpoints, validation, and caching

- `GET /api/people-picker/{page}/{block}?s=...` searches; `?sid=...` validates a selection within the same scope (responses are non-cacheable).
- On save, AppBlocks' `IFormSubmissionProcessor` runs `PeoplePickerService` again for every new or changed SID. Unchanged saved identities keep their stored directory-owned fields during outages.
- By default, a new or changed selection requires a live directory lookup. **Allow cached selection** lets the server reuse people it found during a recent search or SID lookup if the directory becomes unavailable. The cache is scoped to the page, picker, and settings. Entries expire after the configured 1–1440 minutes, on restart, or after a live rejection. The process can cache up to 2,000 entries.
- LDAP calls use the Windows process identity and 1–15s timeouts; search terms and person records are not logged. A search reads the directory in pages of 200 until it has the maximum results of eligible people, so excluded accounts ahead of them do not hide them, and stops after 2,000 candidates or once the timeout has passed for the search as a whole.

## Saving chosen people

A site can keep the people its pickers choose in a table of its own, so its forms and reports can
join their current names and numbers. Name the table beside the other directory settings:

```json
"Directory": {
  "SavedPeople": {
    "Connection": "AppBlocksDb",
    "Table": "ACTIVE_DIRECTORY",
    "Columns": {
      "objectSid": "SID",
      "displayName": "DISPLAY_NAME",
      "mail": "EMAIL",
      "extensionAttribute10": "SN_PRI",
      "telephoneNumber": "TELEPHONE"
    }
  }
}
```

- **Connection** is an application database, such as the one the site's `Schema` folder creates.
  **Table** may carry one schema prefix, such as `dbo.ACTIVE_DIRECTORY`. **Columns** maps directory
  attributes to columns, and must map `objectSid` to the key column. Names are plain names.
- **Checked at startup.** The site stops, naming the setting, when only some of the three are set,
  a name is not plain, `objectSid` is not mapped, a column is named twice, or the connection is not
  an application database. The table and its columns are checked only when a person is written.
- **Which pickers save.** Only pickers with **Save the chosen person** on, such as a request's
  incumbent, and not its manager. Publishing refuses the setting on a site without `Directory:SavedPeople`.
- **When.** When a new or changed selection passes the checks at save, before the form's own save.
  A form save that then fails leaves the row written.
- **What.** The person's SID in the key column, and in each other column the value of its attribute,
  trimmed, with an empty value as NULL. Only attributes among the picker's **Returned attributes**
  are written: a column whose attribute the picker does not return keeps its value. Values are
  written as the directory gives them, so a view that compares service numbers compacts them
  itself, such as `REPLACE(UPPER(SN_PRI), ' ', '')`.
- **How.** An UPDATE by SID, an INSERT when no row changed, and the UPDATE again when the INSERT
  loses a race on the key. When the write fails, the save is refused with "The chosen person could
  not be recorded. Try again in a moment." on the picker, and the cause is logged.

### Unit suggestions from saved people

A **List of values** with a SQL query on the same connection, used by a **Searchable select** with
**Allow free text**, can suggest the units in saved people's display names (`name@unit@service`):

- SQLite: with `p = rtrim(DISPLAY_NAME, replace(DISPLAY_NAME, '@', ''))`, the unit is
  `trim(substr(p, instr(p, '@') + 1, length(p) - instr(p, '@') - 1))`;
- SQL Server: `LTRIM(RTRIM(SUBSTRING(DISPLAY_NAME, CHARINDEX('@', DISPLAY_NAME) + 1, LEN(DISPLAY_NAME) - CHARINDEX('@', REVERSE(DISPLAY_NAME)) - CHARINDEX('@', DISPLAY_NAME))))`;

each `WHERE DISPLAY_NAME LIKE '%@%@%'`, with `SELECT DISTINCT`. `DISTINCT` is case-sensitive on
SQLite, so add `COLLATE NOCASE` and an `ORDER BY` there.

## Extending and testing

Shared types live in `UmbracoAppHost.PeoplePicker`:
- `IPeoplePickerSelectionObserver` — persist canonical contact data after save-time validation. The built-in `PeoplePickerContactTable` is one; see [Saving chosen people](#saving-chosen-people).
- `PeoplePickerService.WasValidated` — verify a changed SID passed the form processor.
- `IPeoplePickerDirectory` — replaceable directory boundary for tests.

```powershell
dotnet test --project plugins/PeoplePicker/tests/UmbracoAppHost.PeoplePicker.Tests.csproj
dotnet build src/UmbracoAppHost.Web/UmbracoAppHost.Web.csproj
npm ci --prefix tests/ui
node --test tests/ui/people-picker.browser.test.mjs
```

The browser fixture serves the plugin's public assets from the SDK static web asset manifest that the reference site's build writes. Set `BUILD_CONFIGURATION` for a Release build or `BROWSER_PATH` for a local Chromium installation.
