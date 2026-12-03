import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { JSDOM } from 'jsdom';

const script = await readFile(new URL('../dist/scripts/app.js', import.meta.url), 'utf8');

for (const narrow of [true, false]) {
  test('the application menu remembers a toggle at ' + (narrow ? 'narrow' : 'wide') + ' width', () => {
    const { window } = new JSDOM('<button class="app-nav-toggle"></button><nav id="app-nav"></nav>', {
      url: 'https://example.test/app/', runScripts: 'outside-only',
    });
    window.matchMedia = () => ({ matches: narrow });
    window.eval(script);
    assert.ok(window.document.body.classList.contains('app-nav-enhanced'));
    const toggle = window.document.querySelector('button');
    assert.equal(toggle.getAttribute('aria-expanded'), String(!narrow));
    toggle.click();
    assert.equal(toggle.getAttribute('aria-expanded'), String(narrow));
    assert.equal(window.localStorage.getItem('app-nav-hidden'), String(!narrow));
    window.close();
  });
}
