import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const stylesheet = await readFile(new URL('../dist/css/app.css', import.meta.url), 'utf8');

test('the form title is styled by its class, whatever heading level the page outline gives it', () => {
  assert.match(stylesheet, /\.app-form>\.app-form-heading\{/);
  assert.doesNotMatch(stylesheet, /\.app-form>h[2-6]\b/);
});
