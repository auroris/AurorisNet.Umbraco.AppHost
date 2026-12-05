// Build both themes, then run `npm ci --prefix tests/ui` and `node --test tests/ui/block-grid-geometry.browser.test.mjs`.
//
// The native block grid partials of Pages and BlockPreviews carry their geometry in data attributes, which the plugins'
// block-grid.css turns into Umbraco's custom properties, instead of style attributes a nonce-based Content Security
// Policy would block. This lays the same grid out both ways under each theme and under Umbraco's bare grid rules (a host
// with its own theme), at a wide and a narrow width, and expects every block and area in the same place.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { existsSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { chromium } from '@playwright/test';

const repo = new URL('../../', import.meta.url);
const read = path => readFile(new URL(path, repo), 'utf8');
const pagesGrid = await read('plugins/Pages/src/wwwroot/App_Plugins/Pages/block-grid.css');
const previewsGrid = await read('plugins/BlockPreviews/src/wwwroot/App_Plugins/BlockPreviews.Host/block-grid.css');
const partials = [
  'plugins/Pages/src/Views/Partials/blockgrid/items.cshtml',
  ...['area', 'areas', 'default'].flatMap(name => [
    `plugins/Pages/src/GridDefaults/Views/Partials/blockgrid/${name}.cshtml`,
    `plugins/BlockPreviews/src/Views/Partials/blockgrid/${name}.cshtml`,
  ]),
];
// Umbraco's umbraco-blockgridlayout.css, as a host's own theme carries it.
const bare = (await read('plugins/WebsiteTheme/Frontend/src/scss/site/_blockgridlayout.scss'))
  .split('\n').filter(line => !line.trimStart().startsWith('//')).join('\n');
const themes = {
  website: await read('plugins/WebsiteTheme/Frontend/dist/css/site.css'),
  application: await read('plugins/ApplicationTheme/Frontend/dist/css/app.css'),
  host: bare,
};

// The markup the partials write. `inline` adds the style attributes they used to write, for the reference layout.
function grid(columns, items, inline) {
  const style = value => inline ? ` style="${value}"` : '';
  const item = ({ id, span, rows = 1, areas }) => `<div class="umb-block-grid__layout-item" data-probe="${id}"
      data-col-span="${span}" data-row-span="${rows}"${style(`--umb-block-grid--item-column-span: ${span}; --umb-block-grid--item-row-span: ${rows};`)}>
      <p>${id}</p>${areas ? container(areas) : ''}</div>`;
  const container = ({ columns: areaColumns, areas }) => `<div class="umb-block-grid__area-container" data-probe="${areas[0].id}-container"
      data-area-grid-columns="${areaColumns}"${style(`--umb-block-grid--area-grid-columns: ${areaColumns};`)}>
      ${areas.map(area => `<div class="umb-block-grid__area" data-probe="${area.id}" data-area-col-span="${area.span}"
        data-area-row-span="${area.rows ?? 1}" data-area-alias="${area.id}" data-grid-columns="${area.span}"${style(
          `--umb-block-grid--grid-columns: ${area.span};--umb-block-grid--area-column-span: ${area.span}; --umb-block-grid--area-row-span: ${area.rows ?? 1};`)}>
        ${layout(area.items)}</div>`).join('')}</div>`;
  const layout = list => list.length ? `<div class="umb-block-grid__layout-container">${list.map(item).join('')}</div>` : '';
  return `<div class="umb-block-grid" data-grid-columns="${columns}"${style(`--umb-block-grid--grid-columns: ${columns};`)}>${layout(items)}</div>`;
}

const page = inline => [
  grid(12, [
    { id: 'columns', span: 12, areas: { columns: 12, areas: [
      { id: 'main', span: 8, items: [{ id: 'main-full', span: 8 }, { id: 'main-tall', span: 4, rows: 2 }, { id: 'main-third', span: 4 }] },
      { id: 'aside', span: 4, items: [{ id: 'aside-full', span: 4 }, { id: 'aside-half', span: 2 }] },
    ] } },
    { id: 'half', span: 6 }, { id: 'quarter', span: 3 }, { id: 'one', span: 1 }, { id: 'wide', span: 30 },
    { id: 'nested', span: 12, areas: { columns: 6, areas: [
      { id: 'left', span: 2, items: [{ id: 'left-item', span: 1 }] },
      { id: 'right', span: 4, rows: 2, items: [{ id: 'right-item', span: 3 }] },
    ] } },
  ], inline),
  grid(10, [{ id: 'tenth', span: 1 }, { id: 'fifth', span: 2 }, { id: 'seven', span: 7 }], inline),
];

let browser;
before(async () => {
  const executablePath = process.env.BROWSER_PATH || (existsSync(chromium.executablePath())
    ? chromium.executablePath() : 'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe');
  browser = await chromium.launch({ executablePath });
});
after(async () => browser?.close());

async function layout(css, inline, width) {
  const view = await browser.newPage({ viewport: { width, height: 900 } });
  try {
    // Gaps make a wrong column count or span move the boxes, not only resize them.
    // AppPageAssets links block-grid.css after the theme's stylesheet; the reference has only the style attributes.
    await view.setContent(`<!doctype html><html><head><style>${css}</style><style>${inline ? '' : pagesGrid}</style>
      <style>.umb-block-grid { --umb-block-grid--column-gap: 10px; --umb-block-grid--row-gap: 10px;
        --umb-block-grid--areas-column-gap: 10px; --umb-block-grid--areas-row-gap: 10px; }
      body { margin: 0; } p { margin: 0; min-height: 20px; }</style></head>
      <body class="site application-blocks">${page(inline).join('')}</body></html>`);
    return await view.$$eval('[data-probe]', nodes => Object.fromEntries(nodes.map(node => {
      const { x, y, width, height } = node.getBoundingClientRect();
      return [node.dataset.probe, [x, y, width, height].map(Math.round)];
    })));
  } finally { await view.close(); }
}

test('Pages and BlockPreviews ship the same grid geometry stylesheet', () => {
  assert.equal(previewsGrid, pagesGrid);
});

test('the native grid partials write no style attributes', async () => {
  for (const path of partials) assert.doesNotMatch(await read(path), /\sstyle\s*=/i, path);
});

for (const [theme, css] of Object.entries(themes)) {
  for (const width of [1200, 600]) {
    test(`data attributes lay the grid out as the style attributes did under the ${theme} theme at ${width}px`, async () => {
      const expected = await layout(css, true, width);
      const actual = await layout(css, false, width);
      assert.deepEqual(actual, expected);
      if (width === 1200) {
        // The reference is a real grid, so a stylesheet that set nothing would not match it by accident.
        assert.ok(expected.half[2] < expected.columns[2] * 0.6, `half should be narrower than a full row: ${expected.half}`);
        assert.ok(expected.aside[0] > expected.main[0], 'aside should sit beside main');
      }
    });
  }
}

test('without block-grid.css the data attributes alone do not lay the grid out', async () => {
  const view = await browser.newPage({ viewport: { width: 1200, height: 900 } });
  try {
    await view.setContent(`<!doctype html><style>${bare} body { margin: 0; }</style>${grid(12, [{ id: 'half', span: 6 }, { id: 'quarter', span: 3 }], false)}`);
    const widths = await view.$$eval('[data-probe]', nodes => nodes.map(node => Math.round(node.getBoundingClientRect().width)));
    assert.equal(new Set(widths).size, 1, 'both items fall back to the same span');
  } finally { await view.close(); }
});
