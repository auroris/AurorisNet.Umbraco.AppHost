// The website theme's behaviour: the menu folded on narrow screens, and its submenus for keyboard and touch.
// Without this script every navigation link is visible.

const openClass = 'is-open';

/** @param {Element} item */
function positionSubmenu(item) {
  item.classList.remove('align-start');
  const panel = item.querySelector(':scope > ul');
  if (panel && panel.getBoundingClientRect().left < 0) item.classList.add('align-start');
}

/**
 * @param {Element} item
 * @param {boolean} open
 */
function setSubmenu(item, open) {
  item.classList.toggle(openClass, open);
  item.querySelector(':scope > .site-submenu-toggle')?.setAttribute('aria-expanded', String(open));
  if (open) positionSubmenu(item);
}

/** @param {Element} [except] the open submenu, and so its ancestors, to leave open */
function closeSubmenus(except) {
  for (const item of document.querySelectorAll('.site-menu .has-submenu.' + openClass)) {
    if (!item.contains(except ?? null)) setSubmenu(item, false);
  }
}

document.documentElement.classList.add('js');

const menuToggle = document.querySelector('.site-nav-toggle');
const nav = document.querySelector('.site-nav');
menuToggle?.addEventListener('click', () => {
  const open = !nav?.classList.contains(openClass);
  nav?.classList.toggle(openClass, open);
  menuToggle.setAttribute('aria-expanded', String(open));
});

// A group's title has no address, so it opens the group as its button does.
for (const item of document.querySelectorAll('.site-menu .has-submenu')) {
  let openedByHover = false;
  item.addEventListener('pointerenter', (event) => {
    if (!(event instanceof PointerEvent) || event.pointerType !== 'mouse'
        || !window.matchMedia('(min-width: 48rem) and (hover: hover)').matches || item.classList.contains(openClass)) return;
    // Hovering another group must not hide the link that currently has keyboard focus.
    const focusedPanel = document.activeElement?.closest('.site-menu .has-submenu > ul');
    if (focusedPanel && !focusedPanel.parentElement?.contains(item)) return;
    closeSubmenus(item);
    setSubmenu(item, true);
    openedByHover = true;
  });
  item.addEventListener('pointerleave', () => {
    if (openedByHover && !item.contains(document.activeElement)) setSubmenu(item, false);
    openedByHover = false;
  });
  const opener = (/** @type {Event} */ event) => {
    event.stopPropagation();
    const open = openedByHover || !item.classList.contains(openClass);
    openedByHover = false;
    closeSubmenus(item);
    setSubmenu(item, open);
  };
  item.querySelector(':scope > .site-submenu-toggle')?.addEventListener('click', opener);
  item.querySelector(':scope > a:not([href])')?.addEventListener('click', opener);
}

window.addEventListener('resize', () => {
  for (const item of document.querySelectorAll('.site-menu .has-submenu.' + openClass)) positionSubmenu(item);
});

document.addEventListener('click', (event) => {
  if (event.target instanceof Element && !event.target.closest('.site-menu')) closeSubmenus();
});

document.addEventListener('keydown', (event) => {
  if (event.key !== 'Escape') return;
  const open = document.activeElement?.closest('.has-submenu.' + openClass);
  if (open) {
    setSubmenu(open, false);
    /** @type {HTMLElement | null} */ (open.querySelector(':scope > .site-submenu-toggle'))?.focus();
  } else {
    closeSubmenus();
  }
});
