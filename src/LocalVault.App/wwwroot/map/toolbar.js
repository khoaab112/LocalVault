'use strict';

const styleNames = {
  liberty: ['🗺️', 'Tiêu chuẩn', 'Liberty'],
  bright: ['☀️', 'Tươi sáng', 'Bright'],
  '3d': ['🏙️', 'Thành phố 3D', 'Liberty 3D'],
  satellite: ['🛰️', 'Vệ tinh', 'Satellite'],
  terrain: ['⛰️', 'Địa hình', 'Terrain'],
  nature: ['🌿', 'Thiên nhiên', 'Nature'],
  pastel: ['🎨', 'Màu dịu', 'Pastel'],
  roads: ['🛣️', 'Giao thông', 'Road Map']
};

const toolPaths = {
  calendar: 'M6 5h12q3 0 3 3v10q0 3-3 3H6q-3 0-3-3V8q0-3 3-3ZM7 3v4m10-4v4M3 10h18M8 14h.2m3.8 0h.2m3.8 0h.2M8 17h.2m3.8 0h.2',
  clock: 'M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0ZM12 7v5l3 2',
  stats: 'M5 2h14q3 0 3 3v14q0 3-3 3H5q-3 0-3-3V5q0-3 3-3ZM7 16V9m5 7v-4m5 4V6',
  globe: 'M22 12A10 10 0 1 1 2 12a10 10 0 1 1 20 0ZM2 12h20M4 7h16M4 17h16M12 2c-6 5-6 15 0 20 6-5 6-15 0-20Z',
  city: 'M2 21h20M4 21V4h10v17m0-10h6v10M7 8h.2m3 0h.2M7 12h.2m3 0h.2M7 16h.2m3 0h.2M17 15h.2M17 18h.2',
  pin: 'M20 10c0 5-8 12-8 12S4 15 4 10a8 8 0 1 1 16 0ZM15 10a3 3 0 1 1-6 0 3 3 0 1 1 6 0Z',
  check: 'm4 12 5 5L20 6',
};

function toolIcon(key) {
  const ns = 'http://www.w3.org/2000/svg';
  const svg = document.createElementNS(ns, 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('aria-hidden', 'true');
  const path = document.createElementNS(ns, 'path');
  path.setAttribute('d', toolPaths[key]);
  svg.append(path);
  return svg;
}

function localizeToolbar() {
  const menu = el('stylesMenu');
  const title = t('Kiểu bản đồ', 'Map style');
  selector.title = title;
  menu.setAttribute('aria-label', title);
  for (const button of menu.children) {
    const [, vi, en] = styleNames[button.value];
    const active = button.value === selector.value;
    button.children[1].textContent = t(vi, en);
    button.setAttribute('aria-checked', String(active));
    if (active) el('styleName').textContent = t(vi, en);
  }
  selector.setAttribute('aria-label', title + ' · ' + el('styleName').textContent);
}

function setupToolbar() {
  const menu = el('stylesMenu');
  function toggle(open) {
    menu.hidden = !open;
    selector.setAttribute('aria-expanded', String(open));
    if (open) {
      toggleCache(false);
      toggleReport(false);
      el('period').hidden = true;
      el('dates').setAttribute('aria-expanded', 'false');
      menu.querySelector('[aria-checked=true]').focus({ preventScroll: true });
      menu.querySelector('[aria-checked=true]').scrollIntoView({ block: 'nearest' });
    }
  }
  for (const [value, [emoji]] of Object.entries(styleNames)) {
    const button = document.createElement('button');
    button.value = value;
    button.tabIndex = -1;
    button.setAttribute('role', 'menuitemradio');
    const icon = document.createElement('span');
    icon.textContent = emoji;
    icon.setAttribute('aria-hidden', 'true');
    button.append(icon, document.createElement('span'), toolIcon('check'));
    button.onclick = () => {
      toggle(false);
      selector.focus();
      if (value === selector.value && !fallback) return;
      selector.value = value;
      selector.onchange();
    };
    menu.append(button);
  }
  localizeToolbar();
  selector.onclick = () => toggle(menu.hidden);
  selector.onkeydown = e => {
    if (['ArrowDown', 'ArrowUp'].includes(e.key)) { e.preventDefault(); toggle(true); }
  };
  menu.onkeydown = e => {
    const current = document.activeElement;
    const target = {
      ArrowDown: current.nextElementSibling || menu.firstElementChild,
      ArrowUp: current.previousElementSibling || menu.lastElementChild,
      Home: menu.firstElementChild, End: menu.lastElementChild
    }[e.key];
    if (target) { e.preventDefault(); target.focus(); }
    if (e.key === 'Escape') { toggle(false); selector.focus(); }
  };
  for (const event of ['focusin', 'pointerdown']) {
    document.addEventListener(event, e => {
      if (!menu.hidden && !menu.contains(e.target) && !selector.contains(e.target)) toggle(false);
    });
  }
  el('periodTitle').before(toolIcon('calendar'));
  el('travelTitle').before(toolIcon('stats'));
  for (const [id, key] of [['year','calendar'], ['month','clock'], ['gap','clock']]) el(id).before(toolIcon(key));
  for (const id of ['from','to']) {
    const field = el(id);
    field.parentElement.append(toolIcon('calendar'));

  }
}
