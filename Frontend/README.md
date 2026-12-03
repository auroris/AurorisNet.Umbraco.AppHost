# Frontend builds

Each renderer owns its Razor views, browser sources, build and npm lockfile. Source hosts reference the plugin projects they use. The plugin’s .NET build runs the locked install and builds its assets when the inputs change.

| Owner | Workspace | Public assets |
|---|---|---|
| WebsiteTheme | [Website frontend](../plugins/WebsiteTheme/Frontend/) | `/dist/css/site.css`, `/dist/scripts/site.js` |
| ApplicationTheme | [Application frontend](../plugins/ApplicationTheme/Frontend/) | `/dist/css/app.css`, `/dist/scripts/app.js` |
| Authentication | [Sign-in frontend](../plugins/Authentication/Frontend/) | `/dist/css/signin.css`, `/dist/scripts/signin.js` |

Run the following in the workspace you are changing.

```powershell
npm ci
npm run build
npm run check
npm test
```

Use `npm run watch` while editing. `npm start` serves the local workspace at `http://127.0.0.1:8000/`. WebsiteTheme also supports `npm run capture -- /en/home --name=home --origin=https://localhost:44393` to capture a running page under its ignored `demo/templates/` directory.

Keep Sass, test fixtures and JS dependencies in the consuming workspace. Themes can style the sign-in component by setting `--apphost-signin-accent` on a containing element.
