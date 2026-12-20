import { UmbLitElement } from "@umbraco-cms/backoffice/lit-element";
import { html, css } from "@umbraco-cms/backoffice/external/lit";
import { umbHttpClient } from "@umbraco-cms/backoffice/http-client";

const pathBase = new URL(import.meta.url).pathname.split("/App_Plugins/")[0];

export default class WelcomeDashboard extends UmbLitElement {
    static properties = { ready: { state: true }, error: { state: true }, alerts: { state: true } };
    static styles = css`
        :host { display: block; padding: var(--uui-size-layout-1); }
        h1 { margin: 0 0 var(--uui-size-space-3); }
        p { margin: 0 0 var(--uui-size-space-5); color: var(--uui-color-text-alt); }
        interactive-report { display: block; min-width: 0; }
        .error { color: var(--uui-color-danger); }
        .posture-banner { margin-bottom: var(--uui-size-space-5); padding: 12px 16px; border-radius: 6px; border: 1px solid var(--uui-color-border); border-left: 4px solid var(--uui-color-warning); background: var(--uui-color-surface); }
        .posture-banner.danger { border-left-color: var(--uui-color-danger); }
        .posture-banner strong { display: block; margin-bottom: 4px; }
        .posture-banner ul { margin: 6px 0 0; padding-left: 1.25rem; }
        .posture-banner li { margin: 2px 0; color: var(--uui-color-text-alt); font-size: 0.92rem; }
    `;

    constructor() {
        super();
        this.ready = false;
        this.error = false;
        this.alerts = [];
        this.loadReport();
        this.loadAlerts();
    }

    async loadAlerts() {
        try {
            const { data, response } = await umbHttpClient.request({
                url: "/umbraco/management/api/v1/apphost/status",
                method: "GET",
                security: [{ type: "http", scheme: "bearer" }],
                throwOnError: false,
                responseStyle: "fields",
            });
            if (response?.ok && Array.isArray(data?.alerts)) {
                this.alerts = data.alerts.filter(a => a.severity === "error" || a.highlightOnWelcome === true);
            }
        } catch {
            // Non-administrators or unavailable status endpoint: leave the Welcome dashboard uncluttered.
        }
    }

    async loadReport() {
        this.error = false;
        try {
            await import(`${pathBase}/umbraco/reports/ui/ir.js`);
            this.ready = true;
        } catch {
            this.error = true;
        }
    }

    render() {
        const hasError = this.alerts.some(a => a.severity === "error");
        return html`
            ${this.alerts.length ? html`
                <div class="posture-banner ${hasError ? "danger" : ""}" role="alert">
                    <strong>Administrator attention required</strong>
                    <ul>
                        ${this.alerts.map(a => html`<li>${a.title}: ${a.detail}</li>`)}
                    </ul>
                    <p style="margin:8px 0 0;font-size:0.88rem;">Open <strong>Settings → Site Status</strong> or <strong>Settings → Health Check → AppHost</strong> for details.</p>
                </div>
            ` : html``}
			<h1>Latest changes</h1>
                ${this.ready ? html`
                    <interactive-report
                        report="umbraco-recent-pages"
                        api-base=${`${pathBase}/umbraco/reports`}
                        download-base=${`${pathBase}/umbraco/report-download`}
                        stylesheet=${`${pathBase}/App_Plugins/BackOfficeExperience/welcome-report.css`}
                        empty-message="No pages match this view."
                    ></interactive-report>
                ` : this.error ? html`
                    <p class="error" role="alert">Could not load the recent changes report.</p>
                    <uui-button look="secondary" label="Try again" @click=${this.loadReport}>Try again</uui-button>
                ` : html`<p role="status">Loading recently changed pages…</p>`}
        `;
    }
}

customElements.define("backoffice-welcome-dashboard", WelcomeDashboard);
