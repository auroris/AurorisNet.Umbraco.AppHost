import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { html, css } from "@umbraco-cms/backoffice/external/lit";
import { umbHttpClient } from "@umbraco-cms/backoffice/http-client";

const formatBytes = bytes => {
    if (bytes >= 1024 ** 3) return `${(bytes / 1024 ** 3).toFixed(1)} GB`;
    if (bytes >= 1024 ** 2) return `${(bytes / 1024 ** 2).toFixed(1)} MB`;
    if (bytes >= 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    return `${bytes} B`;
};

export default class SiteStatusDashboard extends UmbLitElement {
    static properties = {
        status: { state: true },
        loading: { state: true },
        error: { state: true },
        forbidden: { state: true },
    };

    static styles = css`
        :host { display: block; padding: var(--uui-size-layout-1); }
        .header { display: flex; align-items: center; justify-content: space-between; gap: 1rem; margin-bottom: var(--uui-size-space-5); }
        h1 { margin: 0; font-size: 1.5rem; }
        .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(340px, 1fr)); gap: var(--uui-size-space-5); }
        .alerts { display: flex; flex-direction: column; gap: var(--uui-size-space-3); margin-bottom: var(--uui-size-space-5); }
        .alert { border-left: 4px solid var(--uui-color-warning); background: var(--uui-color-surface); border-top: 1px solid var(--uui-color-border); border-right: 1px solid var(--uui-color-border); border-bottom: 1px solid var(--uui-color-border); border-radius: 6px; padding: 12px 16px; }
        .alert.error { border-left-color: var(--uui-color-danger); }
        .alert.info { border-left-color: var(--uui-color-interactive); }
        .alert strong { display: block; margin-bottom: 4px; }
        .alert p { margin: 0; color: var(--uui-color-text-alt); font-size: 0.92rem; }
        dl { display: grid; grid-template-columns: minmax(120px, 160px) 1fr; gap: 8px 14px; margin: 0; }
        dt { font-weight: 600; color: var(--uui-color-text-alt); }
        dd { margin: 0; overflow-wrap: anywhere; font-family: ui-monospace, SFMono-Regular, Consolas, monospace; font-size: 0.9rem; }
        dd.text { font-family: inherit; }
        .badge { display: inline-block; padding: 2px 8px; border-radius: 999px; font-size: 0.8rem; font-weight: 600; font-family: inherit; }
        .badge.ok { background: color-mix(in srgb, var(--uui-color-positive) 15%, transparent); color: var(--uui-color-positive); }
        .badge.warn { background: color-mix(in srgb, var(--uui-color-warning) 20%, transparent); color: var(--uui-color-warning-emphasis, #8a5300); }
        ul.chips { list-style: none; display: flex; flex-wrap: wrap; gap: 6px; padding: 0; margin: 0; }
        ul.chips li { padding: 3px 9px; border-radius: 999px; border: 1px solid var(--uui-color-border); font-size: 0.85rem; }
        table { width: 100%; border-collapse: collapse; font-size: 0.88rem; }
        th, td { text-align: left; padding: 6px 8px; border-bottom: 1px solid var(--uui-color-border); }
        .muted { color: var(--uui-color-text-alt); }
    `;

    constructor() {
        super();
        this.loading = true;
        this.load();
    }

    async load() {
        this.loading = true;
        this.error = undefined;
        this.forbidden = false;
        try {
            const { data, error, response } = await umbHttpClient.request({
                url: "/umbraco/management/api/v1/apphost/status",
                method: "GET",
                security: [{ type: "http", scheme: "bearer" }],
                throwOnError: false,
                responseStyle: "fields",
            });
            if (response?.status === 403 || response?.status === 401) {
                this.forbidden = true;
                this.status = undefined;
            } else if (error || !response?.ok) {
                this.error = error?.detail ?? error?.title ?? `Could not load site status (${response?.status ?? "network error"}).`;
            } else {
                this.status = data;
            }
        } catch (err) {
            this.error = err?.message ?? "Could not load site status.";
        } finally {
            this.loading = false;
        }
    }

    render() {
        if (this.forbidden) {
            return html`<uui-box headline="Site Status"><p class="muted">Site status is available to administrators only.</p></uui-box>`;
        }
        if (this.loading && !this.status) {
            return html`<p role="status">Loading site status…</p>`;
        }
        if (this.error) {
            return html`
                <uui-box headline="Site Status">
                    <p role="alert">${this.error}</p>
                    <uui-button look="secondary" label="Retry" @click=${this.load}>Retry</uui-button>
                </uui-box>
            `;
        }
        const s = this.status;
        if (!s) return html``;
        const d = s.deployment;
        return html`
            <div class="header">
                <h1>AppHost Site Status</h1>
                <uui-button look="secondary" label="Refresh" ?disabled=${this.loading} @click=${this.load}>Refresh</uui-button>
            </div>
            ${s.alerts?.length ? html`
                <div class="alerts" role="region" aria-label="Operational alerts">
                    ${s.alerts.map(a => html`
                        <div class="alert ${a.severity}">
                            <strong>${a.title}</strong>
                            <p>${a.detail}</p>
                        </div>
                    `)}
                </div>
            ` : html``}
            <div class="grid">
                <uui-box headline="Runtime & Hosting">
                    <dl>
                        <dt>Environment</dt><dd class="text">${s.environment}</dd>
                        <dt>CMS Storage</dt><dd class="text">${s.storageMode}</dd>
                        <dt>Host</dt><dd class="text">${s.runningUnderIis ? `IIS (${s.iisAppPool ?? "unknown pool"}, mount ${s.iisVirtualPath ?? "/"})` : "Kestrel / standalone"}</dd>
                        <dt>Instance Root</dt><dd>${s.instanceRoot ?? "(unmanaged)"}</dd>
                        <dt>Content Root</dt><dd>${s.contentRoot}</dd>
                        <dt>Release Fingerprint</dt><dd>${s.installedRelease ?? "(not recorded)"}</dd>
                    </dl>
                </uui-box>
                <uui-box headline="Deployment & Provenance">
                    ${d ? html`
                        <dl>
                            <dt>Site Name</dt><dd class="text">${d.name ?? "—"}</dd>
                            <dt>Build ID</dt><dd>${d.build ?? "—"}</dd>
                            <dt>Umbraco</dt><dd>${d.umbraco ?? "—"}</dd>
                            <dt>Assembly</dt><dd>${d.assembly ?? "—"}</dd>
                            <dt>Source State</dt>
                            <dd class="text">
                                ${d.committed === true ? html`<span class="badge ok">Clean commits</span>`
                                    : d.committed === false ? html`<span class="badge warn">Built with uncommitted changes</span>`
                                    : html`<span class="muted">Not recorded</span>`}
                            </dd>
                        </dl>
                        ${d.sources?.length ? html`
                            <table style="margin-top: 14px;">
                                <thead><tr><th>Repository</th><th>Commit</th><th>Working Tree</th></tr></thead>
                                <tbody>
                                    ${d.sources.map(src => html`
                                        <tr>
                                            <td>${src.name}</td>
                                            <td><code>${src.revision ?? src.commit?.slice(0, 7) ?? "—"}</code></td>
                                            <td>${src.workingTreeChanges ? html`<span class="badge warn">Uncommitted</span>` : html`<span class="badge ok">Clean</span>`}</td>
                                        </tr>
                                    `)}
                                </tbody>
                            </table>
                        ` : html``}
                    ` : html`<p class="muted">Running from a local project checkout. Deployment provenance appears for packaged instances.</p>`}
                </uui-box>
                <uui-box headline="Active Plugins & Themes">
                    <p class="muted" style="margin-top:0;">Enabled AppHost plugins</p>
                    <ul class="chips">
                        ${(s.activePlugins ?? []).map(p => html`<li>${p}</li>`)}
                    </ul>
                    <p class="muted" style="margin-top:16px;">Registered themes</p>
                    <ul class="chips">
                        ${(s.activeThemes ?? []).map(t => html`<li>${t}</li>`)}
                    </ul>
                </uui-box>
                <uui-box headline="Backups & Last Reinstall">
                    <dl>
                        <dt>App Backups</dt><dd class="text">${s.backups?.appBackupCount ?? 0} ${(s.backups?.appBackupCount ?? 0) === 1 ? "folder" : "folders"} (${formatBytes(s.backups?.appBackupBytes ?? 0)})</dd>
                        <dt>SQLite Upgrade Backups</dt><dd class="text">${s.backups?.databaseBackupCount ?? 0} ${(s.backups?.databaseBackupCount ?? 0) === 1 ? "file" : "files"} (${formatBytes(s.backups?.databaseBackupBytes ?? 0)})</dd>
                    </dl>
                    ${s.lastReinstallWarnings?.length ? html`
                        <p class="muted" style="margin-top:14px;">Last reinstall notes:</p>
                        <ul>${s.lastReinstallWarnings.map(w => html`<li>${w}</li>`)}</ul>
                    ` : html`<p class="muted" style="margin-top:14px;">The last reinstall finished with no warnings. Run <strong>Settings → Health Check → AppHost</strong> before upgrading.</p>`}
                </uui-box>
            </div>
        `;
    }
}

customElements.define("apphost-site-status-dashboard", SiteStatusDashboard);
