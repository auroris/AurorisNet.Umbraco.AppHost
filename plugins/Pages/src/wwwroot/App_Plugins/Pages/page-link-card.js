import { BlockPreview, nestedBlockPreviews } from "../ApplicationBlocks/block-preview.js";
import { escape, note } from "../ApplicationBlocks/preview-model.js";

// The card as PageLinkCard.cshtml draws it. The page's own title is known only on the page, so without a label the preview names
// the block; the query string the link carries is noted below the card.
export function pageLinkCardPreview(content) {
    const description = content.description ? `<span class="app-card-description">${escape(content.description)}</span>` : "";
    return `<div class="app-cards app-cards--single"><div class="app-card"><a><span class="app-card-title">${escape(content.label || "Page link card")}</span>${description}</a></div></div>`
        + (content.query ? note(`Adds ?${content.query} to the link.`) : "");
}

export function onInit() { nestedBlockPreviews.set("appPageLinkCard", pageLinkCardPreview); }

export default class PageLinkCardPreview extends BlockPreview {
    renderContent(alias, content) { return pageLinkCardPreview(content); }
}
customElements.define("app-page-link-card-preview", PageLinkCardPreview);
