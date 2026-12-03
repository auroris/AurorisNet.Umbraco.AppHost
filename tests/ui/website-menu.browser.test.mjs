import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { chromium, expect } from '@playwright/test';

const assets = new URL('../../plugins/WebsiteTheme/Frontend/dist/', import.meta.url);
const css = await readFile(new URL('css/site.css', assets), 'utf8');
const js = await readFile(new URL('scripts/site.js', assets), 'utf8');
const menu = `<!doctype html><html><head><style>${css}</style></head><body class="site">
  <button class="site-nav-toggle" aria-controls="site-nav" aria-expanded="false">Menu</button>
  <nav class="site-nav" id="site-nav"><ul class="site-menu"><li class="has-submenu">
    <a href="/group/">Group</a><button class="site-submenu-toggle" aria-expanded="false">More</button>
    <ul><li><a href="/child/">Child page</a></li></ul>
  </li></ul></nav><p>Outside the menu</p><script>${js}</script></body></html>`;

let browser;
before(async () => {
  const executablePath = process.env.BROWSER_PATH || (existsSync(chromium.executablePath())
    ? chromium.executablePath() : 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe');
  browser = await chromium.launch({ executablePath });
});
after(async () => browser?.close());

test('Escape closes a desktop submenu even while the pointer stays over its toggle', async t => {
  const page = await browser.newPage({ viewport: { width: 1200, height: 800 } });
  t.after(() => page.close());
  await page.setContent(menu);
  const toggle = page.getByRole('button', { name: 'More' });
  const child = page.locator('a[href="/child/"]');
  await toggle.hover();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');
  await expect(child).toBeVisible();
  await toggle.click();
  await toggle.press('Escape');
  await expect(toggle).toHaveAttribute('aria-expanded', 'false');
  await expect(child).toBeHidden();
  await page.getByText('Outside the menu').hover();
  await toggle.hover();
  await expect(child).toBeVisible();
});

test('nested navigation is visible on narrow screens when JavaScript is disabled', async t => {
  const page = await browser.newPage({ viewport: { width: 375, height: 700 }, javaScriptEnabled: false });
  t.after(() => page.close());
  await page.setContent(menu);
  await expect(page.locator('.site-submenu-toggle')).toBeHidden();
  await expect(page.getByRole('link', { name: 'Child page' })).toBeVisible();
});

test('dropdowns stay inside the viewport at both ends of a wrapped menu', async t => {
  const page = await browser.newPage({ viewport: { width: 790, height: 700 } });
  t.after(() => page.close());
  const middle = Array.from({ length: 10 }, (_, i) => `<li><a href="/link/${i}">Menu item ${i}</a></li>`).join('');
  const last = '<li class="has-submenu"><a href="/end/">Last</a><button class="site-submenu-toggle">Last submenu</button><ul><li><a href="/last/">Last child</a></li></ul></li>';
  await page.setContent(menu.replace('</ul></nav>', middle + last + '</ul></nav>'));
  for (const [button, link] of [['More', 'Child page'], ['Last submenu', 'Last child']]) {
    const toggle = page.getByRole('button', { name: button });
    await toggle.focus();
    await toggle.press('Enter');
    const child = page.getByRole('link', { name: link });
    await expect(child).toBeVisible();
    const rect = await child.boundingBox();
    assert.ok(rect.x >= 0 && rect.x + rect.width <= 790, `${link} should fit within the viewport, got x=${rect.x}, width=${rect.width}`);
  }
});

test('hovering a sibling does not hide a focused submenu link', async t => {
  const page = await browser.newPage({ viewport: { width: 1200, height: 800 } });
  t.after(() => page.close());
  const other = '<li class="has-submenu"><a href="/other/">Other</a><button class="site-submenu-toggle">Other submenu</button><ul><li><a href="/other/child/">Other child</a></li></ul></li>';
  await page.setContent(menu.replace('</ul></nav>', other + '</ul></nav>'));
  const toggle = page.getByRole('button', { name: 'More' });
  await toggle.focus();
  await toggle.press('Enter');
  await page.keyboard.press('Tab');
  const child = page.getByRole('link', { name: 'Child page' });
  await expect(child).toBeFocused();
  await page.getByRole('button', { name: 'Other submenu' }).hover();
  await expect(child).toBeFocused();
  await expect(child).toBeVisible();
});
