import { BlockPreview, nestedBlockPreviews } from "../ApplicationBlocks/block-preview.js";

import { button } from "../ApplicationBlocks/preview-model.js";

// As PeoplePicker.cshtml draws it: the search button, then Use my details when the block offers it.
const preview = (content = {}) => button(content.label || "Find person")
    + ([true, 1, "1", "true"].includes(content.useMyDetails) ? button("Use my details") : "")
    + '<p class="preview-note">Searches the configured directory scope and fills the containing form’s identity, name and mapped fields.</p>';
export function onInit() { nestedBlockPreviews.set("appPeoplePicker", preview); }
export default class PeoplePreview extends BlockPreview { renderContent(alias, content) { return preview(content); } }
customElements.define("app-people-preview", PeoplePreview);
