import assert from 'node:assert/strict';
import { test } from 'node:test';
import { build } from 'esbuild';
import { JSDOM } from 'jsdom';

// Exercise the published entry point and Umbraco modules from the same installed site.
const origin = process.env.PREVIEW_TEST_ORIGIN;
test('the installed block preview component renders with the registered theme stylesheet', { skip: !origin }, async t => {
    const site = new URL(origin.endsWith('/') ? origin : origin + '/');
    async function read(url) {
        const response = await fetch(url);
        assert.equal(response.status, 200, String(url));
        return response.text();
    }
    const backoffice = new URL('umbraco/', site);
    const page = new JSDOM(await read(backoffice));
    const { imports } = JSON.parse(page.window.document.querySelector('script[type="importmap"]').textContent);
    page.window.close();
    const entry = new URL('App_Plugins/BlockPreviews.Host/entrypoint.js', site);
    const renderer = new URL('../ApplicationBlocks/block-preview.js', entry);
    const stylesheet = new URL('theme-preview.css', site).pathname;
    const bundled = await build({
        stdin: { contents: `import { onInit } from ${JSON.stringify(entry.href)};
            onInit(null, { getByAlias: () => ({ meta: { stylesheets: [${JSON.stringify(stylesheet)}] } }) });` },
        bundle: true, write: false, format: 'iife',
        define: { 'import.meta.url': JSON.stringify(renderer.href) },
        plugins: [{ name: 'installed-modules', setup(builder) {
            builder.onResolve({ filter: /.*/ }, ({ path, importer }) => {
                const url = imports[path] ? new URL(imports[path], backoffice)
                    : new URL(path, importer === '<stdin>' ? site : importer || site);
                assert.equal(url.origin, site.origin);
                return { path: url.href, namespace: 'site' };
            });
            builder.onLoad({ filter: /.*/, namespace: 'site' }, async ({ path }) => ({ contents: await read(path), loader: 'js' }));
        } }],
    });
    const dom = new JSDOM('<body></body>', { url: backoffice.href, runScripts: 'outside-only', pretendToBeVisual: true });
    t.after(() => dom.window.close());
    dom.window.ResizeObserver = class { observe() {} disconnect() {} unobserve() {} };
    dom.window.SVGAElement ??= class extends dom.window.SVGElement {};
    dom.window.matchMedia = () => ({ matches: false, addEventListener() {}, removeEventListener() {} });
    dom.window.fetch = fetch;
    dom.window.eval(bundled.outputFiles[0].text);
    const component = dom.window.document.createElement('app-block-preview');
    component.manifest = { forContentTypeAlias: 'appHtml' };
    component.content = { html: '<h2>Unsaved heading</h2>' };
    dom.window.document.body.append(component);
    await component.updateComplete;
    const frame = component.shadowRoot.querySelector('iframe');
    assert(frame.hasAttribute('inert'));
    const preview = new JSDOM(frame.srcdoc);
    t.after(() => preview.window.close());
    assert.equal(preview.window.document.querySelector('h2').textContent, 'Unsaved heading');
    assert([...preview.window.document.querySelectorAll('link[rel="stylesheet"]')]
        .some(link => new URL(link.getAttribute('href'), site).pathname === stylesheet));
});
