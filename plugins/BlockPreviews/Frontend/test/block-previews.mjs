import assert from 'node:assert/strict';
import { cp, mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { test } from 'node:test';

const assets = new URL('../../src/wwwroot/App_Plugins/BlockPreviews.Host/', import.meta.url);

test('appends each stylesheet from the selected themes once', async t => {
    const root = await mkdtemp(join(tmpdir(), 'apphost-preview-test-'));
    t.after(() => rm(root, { recursive: true, force: true }));
    await writeFile(join(root, 'package.json'), '{"type":"module"}');
    const blocks = join(root, 'ApplicationBlocks');
    await mkdir(blocks);
    await writeFile(join(blocks, 'block-preview.js'),
        'export const previewStylesheets = ["/base.css", "/page.css"];');
    await cp(assets, join(root, 'BlockPreviews.Host'), { recursive: true });
    const { onInit } = await import(pathToFileURL(join(root, 'BlockPreviews.Host', 'entrypoint.js')));
    const { previewStylesheets } = await import(pathToFileURL(join(blocks, 'block-preview.js')));
    onInit();
    onInit(undefined, { getByAlias: () => ({ meta: { stylesheets: '/invalid.css' } }) });
    const registry = { getByAlias: () => ({ meta: { stylesheets: ['/portal/style.css', '/portal/other.css'] } }) };
    onInit(undefined, registry);
    onInit(undefined, registry);
    assert.deepEqual(previewStylesheets, ['/base.css', '/page.css', '/portal/style.css', '/portal/other.css']);
});
