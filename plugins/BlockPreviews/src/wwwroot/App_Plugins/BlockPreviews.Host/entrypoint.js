import { previewStylesheets } from "../ApplicationBlocks/block-preview.js";
export function onInit(_host, registry) {
    const themeStyles = registry?.getByAlias("UmbracoAppHost.PreviewThemeStyles")?.meta?.stylesheets;
    if (!Array.isArray(themeStyles)) return;
    for (const path of themeStyles)
        if (!previewStylesheets.includes(path)) previewStylesheets.push(path);
}
