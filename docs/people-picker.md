# People picker

The **People picker** (`appPeoplePicker`) appears in the Form fields group of the AppBlocks forms container and the Website page grid when the PeoplePicker plugin is installed. Add it inside a form and bind its identity and name settings to writable text fields. It places a search button beside the name field and opens a separate search window. When the bound name field is hidden, the picker displays the name itself and accepts typed names if manual entry is enabled.

## Configuration and access

The published block configures the search OU (or explicitly permits the whole domain), child-OU recursion, search/returned LDAP attributes, account filters, and optional member/backoffice group allowlists. An empty Search OU with Search entire domain off searches `Directory:UserRoot`. Search checks every string value of the configured search attributes, including when using cached results. Returned attributes and field mappings use the first value.

PeoplePicker uses the `AurorisNet.IdentityServer.Directory` library directly. The Authentication plugin owns the backoffice Directory Accounts integration.

With both group lists empty, signed-in visitors who can access the page and form can search and select people. To grant the same access to visitors who have not signed in, turn on **Allow anonymous access**. It defaults to off. When either list contains groups, visitors must belong to an allowed member or backoffice group. Group membership works without a linked Windows SID.

- **Attribute mapping:** one `attribute=formField` pair per line. Each picker owns distinct writable text fields. Optional `mappedField=readOnlyMirrorField` allows manual fallback when the directory returns no value (the form resource must load the mirror with the directory value). Compact-uppercase fields strip whitespace and uppercase input; manual entry can be disabled per picker.
- **Prefill editable fields:** e.g. `mail=contactEmail` fills the address on selection, clears it if the selected person has no directory email, and saves requester edits.

## Endpoints, validation, and caching

- `GET /api/people-picker/{page}/{block}?s=...` searches; `?sid=...` validates a selection within the same scope (responses are non-cacheable).
- On save, AppBlocks' `IFormSubmissionProcessor` runs `PeoplePickerService` again for every new or changed SID. Unchanged saved identities keep their stored directory-owned fields during outages.
- By default, a new or changed selection requires a live directory lookup. **Allow cached selection** lets the server reuse people it found during a recent search or SID lookup if the directory becomes unavailable. The cache is scoped to the page, picker, and settings. Entries expire after the configured 1–1440 minutes, on restart, or after a live rejection. The process can cache up to 2,000 entries.
- LDAP calls use the Windows process identity and 1–15s timeouts; search terms and person records are not logged. A search reads the directory in pages of 200 until it has the maximum results of eligible people, so excluded accounts ahead of them do not hide them, and stops after 2,000 candidates or once the timeout has passed for the search as a whole.

## Extending and testing

Shared types live in `UmbracoAppHost.PeoplePicker`:
- `IPeoplePickerSelectionObserver` — persist canonical contact data after save-time validation.
- `PeoplePickerService.WasValidated` — verify a changed SID passed the form processor.
- `IPeoplePickerDirectory` — replaceable directory boundary for tests.

```powershell
dotnet test --project plugins/PeoplePicker/tests/UmbracoAppHost.PeoplePicker.Tests.csproj
npm ci --prefix tests/ui
node --test tests/ui/people-picker.browser.test.mjs
```

The browser fixture serves the plugin's public assets from its SDK static web asset manifest. Set `BUILD_CONFIGURATION` for a Release build or `BROWSER_PATH` for a local Chromium installation.
