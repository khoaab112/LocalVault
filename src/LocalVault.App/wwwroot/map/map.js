'use strict';
const el = id => document.getElementById(id);
const selector = el('style');
const send = payload => window.chrome?.webview?.postMessage(payload);
const t = (vi, english) => document.documentElement.lang === 'en' ? english : vi;
const format = n => n.toLocaleString(document.documentElement.lang);
const pins = new Map();
const clusterIndexes = new WeakMap();
let placingSelection = false;
let items = [], visible = [], index, map, style, loadTimer;
let fallback = false, tileError = false;
const raster = () => style === 'osm';

function setMapOnly(enabled) {
  document.body.classList.toggle('mapOnly', enabled);
  if (enabled) {
    toggleCache(false);
    for (const [button, panel] of [[selector, 'stylesMenu'], [el('dates'), 'period']]) {
      el(panel).hidden = true;
      button.setAttribute('aria-expanded', 'false');
    }
  }
}

window.chrome?.webview?.addEventListener?.('message', ({ data }) => {
  if (data.type === 'mapOnly') setMapOnly(data.enabled);
});

try {
  const saved = localStorage.getItem('lvMapStyle');
  if (Object.hasOwn(styleNames, saved)) selector.value = saved;
} catch { /* Preferences can be disabled in WebView2. */ }

let heatEnabled = false, styleReady = false;
const heat = el('heat');
function syncHeat() {
  const active = heatEnabled && !raster();
  heat.disabled = !items.length || raster();
  heat.setAttribute('aria-pressed', String(active));
  if (!map || raster() || !styleReady) return;
  if (!active || !items.length) {
    if (map.getLayer('density')) map.removeLayer('density');
    if (map.getSource('photos')) map.removeSource('photos');
    return;
  }
  // A local GeoJSON source keeps media IDs, filenames and thumbnails out of the style.
  const data = { type: 'FeatureCollection', features: items.map(it => ({
    type: 'Feature', properties: {}, geometry: { type: 'Point', coordinates: [it.lng, it.lat] }
  })) };
  if (map.getSource('photos')) {
    map.getSource('photos').setData(data);
    return;
  }
  // Preserve point precision at street level instead of enlarging low-zoom tiles.
  map.addSource('photos', { type: 'geojson', data, maxzoom: 18, tolerance: 0 });
  map.addLayer({
    id: 'density', type: 'heatmap', source: 'photos',
    paint: {
      'heatmap-radius': ['interpolate', ['linear'], ['zoom'], 1, 14, 7, 12, 11, 9, 14, 7, 17, 5],
      'heatmap-intensity': 1,
      'heatmap-opacity': 0.87,
      'heatmap-color': ['interpolate', ['linear'], ['heatmap-density'],
        0, 'rgba(27,107,255,0)', .1, '#2972ff', .27, '#10d5dc', .48, '#ffed62',
        .72, '#ff9226', 1, '#e81649']
    }
  });
}
heat.onclick = () => {
  if (focusedPhoto) dismissFocus();
  if (tripEnabled) setTrip(false);
  heatEnabled = !heatEnabled;
  syncHeat();
  refresh();
};

const storage = el('storage');
const cachePanel = el('cache');
let polling;
function toggleCache(open) {
  clearInterval(polling);
  cachePanel.hidden = !open;
  storage.setAttribute('aria-expanded', String(open));
  if (open) {
    send({ type: 'cacheInfo' });
    polling = setInterval(() => send({ type: 'cacheInfo' }), 2500);
  }
}
storage.onclick = () => toggleCache(cachePanel.hidden);
document.addEventListener('pointerdown', e => {
  if (!cachePanel.hidden && !cachePanel.contains(e.target) && !storage.contains(e.target)) toggleCache(false);
});
document.addEventListener('keydown', e => {
  if (e.key === 'Escape' && !cachePanel.hidden) { toggleCache(false); storage.focus(); }
});
el('clear').onclick = () => {
  el('clear').disabled = true;
  send({ type: 'clearTiles' });
};
window.chrome?.webview?.addEventListener?.('message', ({ data }) => {
  if (data.type !== 'cacheInfo') return;
  el('usage').max = data.limit;
  el('usage').value = data.bytes;
  const used = data.bytes && data.bytes < 10000 ? '< 0.01' : format(data.bytes / 1000000);
  el('capacity').textContent = used + ' / ' + format(data.limit / 1000000) + ' MB';
  el('clear').disabled = data.bytes === 0;
});
function localizeTools() {
  heat.title = el('heatText').textContent = t('Bản đồ nhiệt', 'Heatmap');
  heat.setAttribute('aria-label', heat.title);
  storage.title = el('cacheTitle').textContent = t('Bộ nhớ đệm ô bản đồ', 'Map tile cache');
  storage.setAttribute('aria-label', storage.title);
  storage.hidden = !window.chrome?.webview?.addEventListener;
  el('policy').textContent = t('Tự dọn các ô ít dùng khi đầy. Xóa bộ nhớ đệm không ảnh hưởng đến ảnh và video.',
    'Least recently used tiles are removed when full. Clearing tiles keeps your photos and videos.');
  el('clear').textContent = t('Xóa bộ nhớ đệm', 'Clear tile cache');
}

function notice() {
  const message = !items.length && library.length ? t('Không có mục trong khoảng này. Chọn Thời gian để bỏ lọc.', 'No matches. Open Dates to reset.')
    : !items.length ? t('Chưa có ảnh hoặc video có GPS.', 'No geotagged items yet.')
    : tripEnabled && stops.length < 2 ? t('Chưa có chuyến với hai điểm cách nhau ít nhất 75 m.', 'No trip has two stops at least 75 m apart.')
    : tileError ? t('Không tải được một số ô bản đồ.', 'Some map tiles are unavailable.')
    : fallback ? t('Không tải được nền đã chọn. Đang dùng OpenStreetMap.', 'Selected basemap unavailable. Using OpenStreetMap.')
    : !tripEnabled && tilted(style) && map.getZoom() < 14 ? t('Phóng to để xem các tòa nhà 3D.', 'Zoom in to see 3D buildings.')
    : '';
  el('notice').textContent = message;
  el('notice').hidden = !message;
}

function openPhoto(id) {
  pausePlayback();
  if (focusedPhoto && focusedPhoto.id !== id) dismissFocus();
  send({ type: 'openMedia', id, ...(range.from || range.to ? range : {}),
    ...(tripEnabled && stops.length ? { tripIds: items.map(it => it.id) } : {}) });
}

function openArea(group, label) {
  pausePlayback();
  if (group.length) send({ type: 'openCluster', ids: group.map(it => it.id),
    label: label || t('Khu vực trên bản đồ', 'Map area') });
}

function activate(feature) {
  const p = feature.properties;
  if (!p.cluster) return openPhoto(items[p.cover].id);
  const [lng, lat] = feature.geometry.coordinates;
  const next = index.getClusterExpansionZoom(p.cluster_id);
  if (zoom() < 15 && next <= 17) {
    move(lng, lat, Math.min(next, 16));
    return;
  }
  const group = index.getLeaves(p.cluster_id, Infinity).map(f => items[f.properties.cover]);
  openArea(group, group.every(it => it.place === group[0].place) ? group[0].place : '');
}

function makePin(feature, size, gap) {
  const p = feature.properties;
  const it = items[p.cover];
  const button = document.createElement('button');
  button.className = p.cluster ? 'pin stack' : 'pin';
  button.style.setProperty('--pin-size', size + 'px');
  button.title = p.cluster ? t(`${format(p.point_count)} mục`, `${format(p.point_count)} items`)
    : it.place || it.name || t('Mở', 'Open');
  button.setAttribute('aria-label', button.title);
  button.innerHTML = '<svg viewBox="0 0 24 24"><rect x="3" y="4" width="18" height="16" rx="3"/><circle cx="9" cy="9" r="1.5"/><path d="m4 17 5-4 3 2 4-5 5 6"/></svg>';
  if (it.thumb) {
    const image = new Image();
    image.alt = '';
    image.onerror = () => image.remove();
    image.src = 'https://localvault.thumbs/' + it.thumb.split('/').map(encodeURIComponent).join('/');
    button.append(image);
  }
  if (it.isVideo) button.append(Object.assign(document.createElement('i'), { textContent: '▶' }));
  if (p.cluster) button.append(Object.assign(document.createElement('b'), { textContent: format(p.point_count) }));
  button.onclick = event => { event.stopPropagation(); activate(feature); };
  const [lng, lat] = feature.geometry.coordinates;
  if (raster()) {
    const icon = L.divIcon({ html: button, className: '', iconSize: [size, size], iconAnchor: [size / 2, size + gap] });
    return L.marker([lat, lng], { icon, keyboard: false }).addTo(map);
  }
  const wrapper = document.createElement('div');
  wrapper.append(button);
  return new maplibregl.Marker({ element: wrapper, anchor: 'bottom', offset: [0, -gap] })
    .setLngLat([lng, lat]).addTo(map);
}

// Use Leaflet's 256-pixel zoom convention across both renderers.
function zoom() { return map.getZoom() + (raster() ? 0 : 1); }
function move(lng, lat, level) {
  if (raster()) map.setView([lat, lng], level, { animate: false });
  else map.jumpTo({ center: [lng, lat], zoom: level - 1 });
}

function clearPins() {
  pins.forEach(pin => pin.remove());
  pins.clear();
}

function refresh() {
  if (placingSelection || !map || !index) return;
  const b = map.getBounds();
  const box = [b.getWest(), b.getSouth(), b.getEast(), b.getNorth()];
  const keep = new Set();
  const level = zoom();
  const density = heatEnabled && !raster();
  const size = density ? 26 : level < 8 ? 36 : level < 12 ? 32 : 28;
  // Keep the overview clear and leave the hot spot visible below its thumbnail.
  const showPhotos = !density || level >= 11;
  for (const f of showPhotos ? index.getClusters(box, Math.floor(level)) : []) {
    if (overlapsFocus(f.geometry.coordinates)) continue;
    const key = (density ? 'h' : 'p') + size + ':' + (f.properties.cluster ? 'c' + f.id : f.properties.cover);
    keep.add(key);
    if (!pins.has(key)) pins.set(key, makePin(f, f.properties.cluster ? size : size - 2, density ? 12 : 5));
  }
  for (const [key, pin] of pins) {
    if (!keep.has(key)) { pin.remove(); pins.delete(key); }
  }
  const width = el('map').clientWidth, height = el('map').clientHeight;
  visible = items.filter(it => {
    if (it.lng < box[0] || it.lng > box[2] || it.lat < box[1] || it.lat > box[3]) return false;
    if (!tilted(style)) return true;
    const point = map.project([it.lng, it.lat]);
    return point.x >= 0 && point.x <= width && point.y >= 0 && point.y <= height;
  });
  const n = visible.length;
  el('view').disabled = !n;
  el('view').textContent = n
    ? t(`Xem ${format(n)} mục trong vùng`, `View ${format(n)} ${n === 1 ? 'item' : 'items'} in area`)
    : t('Vùng này trống', 'No items here');
  notice();
}

function fit() {
  if (!items.length) return;
  const bounds = L.latLngBounds(items.map(it => [it.lat, it.lng]));
  if (bounds.getNorthEast().equals(bounds.getSouthWest())) {
    move(bounds.getWest(), bounds.getSouth(), 15);
    return;
  }
  const top = Math.min(134, el('map').clientHeight / 3);
  const bottom = stops.length ? Math.min(155, el('map').clientHeight / 3) : 84;
  if (raster()) map.fitBounds(bounds, {
    paddingTopLeft: [54, top], paddingBottomRight: [64, bottom], maxZoom: 14, animate: false
  });
  else map.fitBounds([[bounds.getWest(), bounds.getSouth()], [bounds.getEast(), bounds.getNorth()]], {
    padding: { top, left: 54, right: 64, bottom }, maxZoom: 13, duration: 0
  });
}

function loadMap(next, failed = false) {
  pausePlayback();
  removeFocusMarker();
  const center = map?.getCenter() || { lng: 108.2022, lat: 16.0544 };
  const level = map ? zoom() : 5;
  clearTimeout(loadTimer);
  clearPins();
  routeLayer?.remove();
  routeLayer = null;
  stopMarker?.remove();
  stopMarker = null;
  if (map) {
    map.off('moveend', refresh);
    map.remove();
    map = null;
  }
  styleReady = false;
  style = next;
  fallback = failed;
  tileError = false;
  const container = document.createElement('div');
  container.id = 'map';
  el('map').replaceWith(container);
  const osmCredit = '© OpenStreetMap contributors';
  if (raster()) {
    el('credit').textContent = osmCredit;
    map = L.map(container, { minZoom: 2, maxZoom: 18, zoomControl: false, attributionControl: false,
      maxBounds: [[-85.0511, -180], [85.0511, 180]] }).setView([center.lat, center.lng], Math.round(level));
    L.control.zoom({ position: 'topright', zoomInTitle: t('Phóng to', 'Zoom in'), zoomOutTitle: t('Thu nhỏ', 'Zoom out') }).addTo(map);
    L.tileLayer('https://localvault.tiles/{z}/{x}/{y}.png', { noWrap: true, maxZoom: 18 })
      .on('loading', () => { tileError = false; notice(); })
      .on('tileerror', () => { tileError = true; notice(); })
      .addTo(map);
  } else {
    el('credit').textContent = 'OpenFreeMap · © OpenMapTiles · ' + osmCredit;
    if (relief(next)) {
      const link = document.createElement('a');
      link.href = 'https://mapterhorn.com/attribution/';
      link.target = '_blank';
      link.rel = 'noopener noreferrer';
      link.textContent = '© Mapterhorn';
      el('credit').append(' · ', link);
    }
    const useBackup = () => {
      if (el('map') !== container) return;
      loadMap('osm', true);
    };
    try {
      map = new maplibregl.Map({
        container, center: [center.lng, center.lat], zoom: level - 1,
        style: null,
        minZoom: 1, maxZoom: 17, renderWorldCopies: false, attributionControl: false,
        pitch: tilted(next) ? 48 : 0, dragRotate: false, pitchWithRotate: false,
        touchPitch: false, maxPitch: tilted(next) ? 60 : 0,
        locale: { 'NavigationControl.ZoomIn': t('Phóng to', 'Zoom in'), 'NavigationControl.ZoomOut': t('Thu nhỏ', 'Zoom out') }
      });
      map.touchZoomRotate.disableRotation();
      map.addControl(new maplibregl.NavigationControl({ showCompass: false }));
      loadTimer = setTimeout(useBackup, 18000);
      map.once('style.load', () => {
        if (el('map') !== container) return;
        styleReady = true;
        syncRoute();
        syncHeat();
      });
      map.once('load', () => {
        if (el('map') === container) clearTimeout(loadTimer);
      });
      map.on('error', event => {
        if (el('map') !== container) return;
        if (event.sourceId === 'mapterhorn' && next === 'satellite') {
          queueMicrotask(useBackup);
        } else if (!map.getStyle() || (event.sourceId === 'openmaptiles' && !event.tile)) {
          queueMicrotask(useBackup);
        } else { tileError = true; notice(); }
      });
      map.on('sourcedata', event => {
        if (event.tile?.state === 'loaded' && tileError) { tileError = false; notice(); }
      });
      map.on('webglcontextlost', useBackup);
      const base = next === 'bright' ? 'bright' : 'liberty';
      fetch('https://tiles.openfreemap.org/styles/' + base)
        .then(response => {
          if (!response.ok) throw new Error('Style unavailable');
          return response.json();
        })
        .then(json => {
          if (el('map') === container) map.setStyle(paintBase(json, next));
        })
        .catch(useBackup);
    } catch { useBackup(); return; }
  }
  syncHeat();
  syncRoute();
  map.on('dragstart', pausePlayback);
  map.on('moveend', refresh);
  showFocusMarker();
  refresh();
}

selector.onchange = () => {
  localizeToolbar();
  try { localStorage.setItem('lvMapStyle', selector.value); } catch {}
  if (items.length) loadMap(selector.value);
};
el('fit').onclick = () => { dismissFocus(); fit(); };
el('view').onclick = () => openArea(visible);

window.lvSetState = payload => {
  setMapOnly(!!payload.mapOnly);
  document.documentElement.lang = payload.lang === 'en' ? 'en' : 'vi';
  document.body.classList.toggle('dark', payload.theme === 'dark');
  localizeToolbar();
  el('fit').title = el('fitText').textContent = t('Toàn bộ', 'Fit all');
  if (!payload.reuseItems) library = payload.items || [];
  if (payload.focus) {
    focusedPhoto = payload.focus;
    heatEnabled = false;
    toggleCache(false);
    el('period').hidden = true;
    el('dates').setAttribute('aria-expanded', 'false');
    range = { from: '', to: '' };
    tripEnabled = false;
    el('trip').setAttribute('aria-pressed', 'false');
  } else if (focusedPhoto) {
    focusedPhoto = library.find(it => it.id === focusedPhoto.id) || null;
  }
  renderItems(payload);
};

function renderItems(payload) {
  if (!payload.focus && payload.fitBounds) focusedPhoto = null;
  removeFocusMarker();
  filtered = range.from || range.to ? library.filter(it => inRange(it, range)) : library;
  const previous = payload.fitBounds === false ? report?.trips[tripIndex]?.media[0].id : undefined;
  report = tripEnabled ? analyzeTravel(filtered, Number(el('gap').value)) : null;
  tripIndex = previous == null || !report ? 0 : Math.max(0, report.trips.findIndex(trip => trip.media[0].id === previous));
  displaySelection(payload);
}

function displaySelection(payload) {
  pausePlayback();
  const active = report?.trips[tripIndex];
  items = active?.media ?? filtered;
  stops = active?.stops ?? [];
  stopIndex = 0;
  localizeJourney();
  updateReport();
  syncRoute();
  localizeTools();
  syncHeat();
  el('actions').hidden = !items.length;
  clearPins();
  if (!items.length && !focusedPhoto) { visible = []; index = null; notice(); return; }
  // Each filter or data reload creates a new array. Returning to the same
  // selection can reuse its spatial index without retaining stale libraries.
  index = clusterIndexes.get(items);
  if (!index) {
    const selection = items;
    index = new Supercluster({
      radius: 36, extent: 256, maxZoom: 18,
      map: props => ({ cover: props.cover }),
      reduce: (acc, props) => {
        const current = selection[acc.cover], candidate = selection[props.cover];
        if (candidate.thumb && (!current.thumb || (current.isVideo && !candidate.isVideo)))
          acc.cover = props.cover;
      }
    }).load(items.map((it, cover) => ({
      type: 'Feature', geometry: { type: 'Point', coordinates: [it.lng, it.lat] }, properties: { cover }
    })));
    clusterIndexes.set(items, index);
  }
  // resize and jumpTo both emit moveend synchronously. Draw only at the final camera position.
  placingSelection = true;
  try {
    if (!map || style !== selector.value) loadMap(selector.value);
    if (raster()) map.invalidateSize(); else map.resize();
    if (payload.focus) move(payload.focus.lng, payload.focus.lat, payload.focusZoom || 15);
    else if (payload.fitBounds !== false) fit();
  } finally { placingSelection = false; }
  if (!focusMarker) showFocusMarker();
  refresh();
}
setupToolbar();
setupJourney();
send({ type: 'ready' });
