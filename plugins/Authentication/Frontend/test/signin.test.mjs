import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import { JSDOM } from 'jsdom';

test('the sign-in form toggles password visibility and announces its target', async () => {
  const script = await readFile(new URL('../dist/scripts/signin.js', import.meta.url), 'utf8');
  const { window } = new JSDOM('<div class="app-password-field"><input type="password" id="secret"><button hidden></button></div>', { runScripts: 'outside-only' });
  window.eval(script);
  const toggle = window.document.querySelector('button');
  const input = window.document.querySelector('input');
  assert.equal(toggle.hidden, false);
  assert.equal(toggle.getAttribute('aria-controls'), input.id);
  toggle.click();
  assert.equal(input.type, 'text');
  assert.equal(toggle.getAttribute('aria-label'), 'Hide password');
  toggle.click();
  assert.equal(input.type, 'password');
  window.close();
});
