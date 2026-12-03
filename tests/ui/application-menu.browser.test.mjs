import { test, before, after } from 'node:test';
import { existsSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { chromium, expect } from '@playwright/test';

const assets = new URL('../../plugins/ApplicationTheme/Frontend/dist/', import.meta.url);
const css = await readFile(new URL('css/app.css', assets), 'utf8');
const js = await readFile(new URL('scripts/app.js', assets), 'utf8');
const shell = `<!doctype html><html><head><meta name="viewport" content="width=device-width, initial-scale=1">
  <style>${css}</style></head><body class="app"><header class="app-header">
  <button class="app-nav-toggle" aria-controls="app-nav" aria-expanded="true">Menu</button></header>
  <div class="app-frame"><nav class="app-nav" id="app-nav"><a href="#navigation">Site navigation</a></nav>
  <main class="app-main" id="main"><a href="#content">Page content</a></main></div>
  <script nonce="app-test">${js}</script></body></html>`;

let browser;
before(async () => {
  const executablePath = process.env.BROWSER_PATH || (existsSync(chromium.executablePath())
    ? chromium.executablePath() : 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe');
  browser = await chromium.launch({ executablePath });
});
after(async () => browser?.close());

for (const mode of ['JavaScript disabled', 'script blocked by CSP', 'script allowed by nonce']) {
  test(`narrow screens keep navigation and page links usable with ${mode}`, async t => {
    const page = await browser.newPage({ viewport: { width: 375, height: 700 }, javaScriptEnabled: mode !== 'JavaScript disabled' });
    t.after(() => page.close());
    await page.route('https://theme.test/', route => route.fulfill({
      contentType: 'text/html', body: shell,
      headers: { 'Content-Security-Policy': mode === 'script blocked by CSP' ? "script-src 'none'" : "script-src 'nonce-app-test'" },
    }));
    await page.goto('https://theme.test/');
    const toggle = page.locator('.app-nav-toggle');
    if (mode === 'script allowed by nonce') {
      await expect(toggle).toHaveAttribute('aria-expanded', 'false');
      await toggle.click();
    } else {
      await expect(toggle).toBeHidden();
    }
    await page.getByRole('link', { name: 'Site navigation' }).click();
    await expect(page).toHaveURL(/#navigation$/);
    if (mode === 'script allowed by nonce') await toggle.click();
    await page.getByRole('link', { name: 'Page content' }).click();
    await expect(page).toHaveURL(/#content$/);
  });
}
