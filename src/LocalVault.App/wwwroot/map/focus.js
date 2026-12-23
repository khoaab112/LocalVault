'use strict';

// Anchor the tip at the original GPS point, independent of the cluster centroid.
let focusedPhoto = null, focusMarker = null;

function removeFocusMarker() {
  focusMarker?.remove();
  focusMarker = null;
}

function dismissFocus() {
  removeFocusMarker();
  focusedPhoto = null;
  refresh();
}

function showFocusMarker() {
  removeFocusMarker();
  const it = focusedPhoto;
  if (!it || !map) return;
  const root = document.createElement('div');
  root.className = 'focusAnchor';
  root.innerHTML = `
    <button class="focusPin">
      <svg viewBox="0 0 28 36" aria-hidden="true">
        <path d="M14 1C7.37 1 2 6.37 2 13C2 21.5 14 34 14 34S26 21.5 26 13C26 6.37 20.63 1 14 1Z"/>
        <circle cx="14" cy="13" r="4.5"/>
      </svg>
    </button>
    <div class="focusCard">
      <button class="focusPhoto">
        <span class="focusInfo"><strong></strong><span></span><small></small></span>
      </button>
      <div class="focusActions">
        <button class="focusClose">
          <svg width="16" height="16" viewBox="0 0 16 16" aria-hidden="true">
            <path d="M3 3l10 10M13 3L3 13" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/>
          </svg>
        </button>
        <button class="focusMaps">
          <svg width="18" height="20" viewBox="0 0 24 28" aria-hidden="true">
            <path fill="#34a853" d="M2 10a10 10 0 1 1 20 0c0 7-7 10-9 16a1 1 0 0 1-2 0C9 20 2 17 2 10"/>
            <path fill="#fbbc04" d="M2 10a10 10 0 0 0 3.3 7.7L12 10 6 3Z"/>
            <path fill="#4285f4" d="M2 10a10 10 0 0 1 14-9.2L8 10Z"/>
            <path fill="#ea4335" d="M5 3a10 10 0 0 1 13.8-.4L12 10Z"/>
            <circle cx="12" cy="10" r="3.8" fill="var(--surface)"/>
          </svg>
        </button>
      </div>
    </div>`;
  const pin = root.querySelector('.focusPin');
  const photo = root.querySelector('.focusPhoto');
  const close = root.querySelector('.focusClose');
  const title = it.name || t('Ảnh đang xem', 'Selected photo');
  const coords = it.lat.toFixed(5) + ', ' + it.lng.toFixed(5);
  pin.title = photo.title = t('Mở lại ', 'Reopen ') + title;
  pin.setAttribute('aria-label', pin.title);
  close.title = t('Bỏ ghim ảnh đang xem', 'Dismiss selected photo');
  close.setAttribute('aria-label', close.title);
  const maps = root.querySelector('.focusMaps');
  maps.title = t('Mở vị trí này trên Google Maps', 'Open this location in Google Maps');
  maps.setAttribute('aria-label', maps.title);
  maps.onclick = () => send({ type: 'openGoogleMaps', id: it.id });
  root.querySelector('strong').textContent = title;
  root.querySelector('.focusInfo span').textContent = it.place || t('Vị trí GPS', 'GPS location');
  root.querySelector('small').textContent = coords;
  if (it.thumb) {
    const image = new Image();
    image.alt = '';
    image.onerror = () => image.remove();
    image.src = 'https://localvault.thumbs/' + it.thumb.split('/').map(encodeURIComponent).join('/');
    photo.prepend(image);
  }
  if (it.id == null) {
    pin.title = coords;
    pin.setAttribute('aria-label', coords);
    pin.disabled = true;
    root.querySelector('.focusCard').remove();
  } else {
    pin.onclick = photo.onclick = () => openPhoto(it.id);
  }
  close.onclick = dismissFocus;
  L.DomEvent.disableClickPropagation(root);
  if (raster()) {
    const icon = L.divIcon({ html: root, className: 'focusLeaflet', iconSize: [0, 0], iconAnchor: [0, 0] });
    focusMarker = L.marker([it.lat, it.lng], { icon, keyboard: false, zIndexOffset: 10000 }).addTo(map);
  } else {
    focusMarker = new maplibregl.Marker({ element: root, anchor: 'center' })
      .setLngLat([it.lng, it.lat]).addTo(map);
  }
}

function overlapsFocus(coordinates) {
  if (!focusedPhoto) return false;
  const project = (lng, lat) => raster() ? map.latLngToContainerPoint([lat, lng]) : map.project([lng, lat]);
  const center = project(focusedPhoto.lng, focusedPhoto.lat);
  const point = project(...coordinates);
  return Math.abs(center.x - point.x) < 45 && Math.abs(center.y - point.y) < 42;
}
