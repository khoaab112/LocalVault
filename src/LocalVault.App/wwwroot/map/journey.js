'use strict';

let library = [], range = { from: '', to: '' };
let tripEnabled = false, stops = [], stopIndex = 0;
let routeLayer, stopMarker;

function inRange(it, { from, to }) {
  return (!from || it.day >= from) && (!to || it.day <= to);
}

function setupDates() {
  const year = el('year'), month = el('month');
  const from = el('from'), to = el('to');
  const panel = el('period');
  const read = () => ({ from: from.value, to: to.value });
  function preview() {
    const invalid = (from.value && to.value && from.value > to.value) || !from.validity.valid || !to.validity.valid;
    el('apply').disabled = !!invalid;
    el('matches').classList.toggle('invalid', !!invalid);
    for (const field of [from, to]) {
      const display = field.parentElement.querySelector('span');
      display.classList.toggle('placeholder', !field.value);
      display.textContent = field.value ? shortDate(field.value) : t('ngày/tháng/năm', 'mm/dd/yyyy');
    }
    const dates = read();
    let count = 0;
    for (const item of library) if (inRange(item, dates)) count++;
    el('matches').textContent = invalid ? t('Kiểm tra lại khoảng ngày', 'Check the date range')
      : t(`${format(count)} mục`, `${format(count)} items`);
  }
  function close() {
    panel.hidden = true;
    el('dates').setAttribute('aria-expanded', 'false');
  }
  el('dates').onclick = () => {
    if (!panel.hidden) return close();
    toggleCache(false);
    year.replaceChildren(new Option(t('Mọi năm', 'All years'), ''));
    const years = [...new Set(library.filter(it => it.day).map(it => it.day.slice(0, 4)))].sort().reverse();
    for (const y of years) year.add(new Option(y, y));
    month.replaceChildren(new Option(t('Cả năm', 'All months'), ''));
    for (let m = 1; m <= 12; m++) {
      const label = new Date(2020, m - 1, 1).toLocaleString(document.documentElement.lang, { month: 'long' });
      month.add(new Option(label, String(m).padStart(2, '0')));
    }
    from.value = range.from;
    to.value = range.to;
    if (range.from && range.from.slice(0, 4) === range.to.slice(0, 4)) {
      year.value = range.from.slice(0, 4);
      if (range.from.slice(0, 7) === range.to.slice(0, 7)) month.value = range.from.slice(5, 7);
    }
    month.disabled = !year.value;
    panel.hidden = false;
    el('dates').setAttribute('aria-expanded', 'true');
    preview();
  };
  year.onchange = month.onchange = () => {
    const y = year.value, m = month.value;
    month.disabled = !y;
    if (!y) month.value = '';
    from.value = y ? y + '-' + (m || '01') + '-01' : '';
    const last = m ? new Date(Number(y), Number(m), 0).getDate() : 31;
    to.value = y ? y + '-' + (m || '12') + '-' + last : '';
    preview();
  };
  from.oninput = to.oninput = () => {
    year.value = month.value = '';
    month.disabled = true;
    preview();
  };
  function apply(next) {
    range = next;
    close();
    renderItems({ fitBounds: true });
  }
  panel.onsubmit = e => { e.preventDefault(); if (!el('apply').disabled) apply(read()); };
  el('reset').onclick = () => apply({ from: '', to: '' });
  document.addEventListener('pointerdown', e => {
    if (!panel.hidden && !panel.contains(e.target) && !el('dates').contains(e.target)) close();
  });
  document.addEventListener('keydown', e => {
    if (!panel.hidden && e.key === 'Escape') { close(); el('dates').focus(); }
  });
}

function localizeJourney() {
  const active = range.from || range.to;
  el('dateText').textContent = active ? t(`Đã lọc · ${format(filtered.length)}`, `Filtered · ${format(filtered.length)}`)
    : t('Thời gian', 'Dates');
  el('dates').classList.toggle('filtered', !!active);
  el('dates').title = el('periodTitle').textContent = t('Lọc thời gian', 'Filter by date');
  el('dates').setAttribute('aria-label', el('dates').title);
  el('year').setAttribute('aria-label', t('Năm', 'Year'));
  el('month').setAttribute('aria-label', t('Tháng', 'Month'));
  el('fromLabel').textContent = t('Từ ngày', 'From');
  el('toLabel').textContent = t('Đến ngày', 'Through');
  el('dateHint').textContent = t('Dùng ngày nhập nếu thiếu ngày chụp.', 'Import date is used when capture date is missing.');
  el('apply').textContent = t('Áp dụng', 'Apply');
  el('reset').textContent = t('Bỏ lọc', 'Reset');
  el('tripText').textContent = t('Hành trình', 'Journey');
  el('trip').title = t('Hành trình du lịch', 'Travel journey');
  el('trip').setAttribute('aria-label', el('trip').title);
  el('prevStop').title = t('Điểm trước', 'Previous stop');
  el('nextStop').title = t('Điểm sau', 'Next stop');
}

let report, filtered = [], tripIndex = 0, shown = 0;
let timer = null, speed = 1;

function shortDate(day) {
  return new Date(day + 'T12:00:00').toLocaleDateString(document.documentElement.lang, { day: '2-digit', month: '2-digit', year: 'numeric' });
}

function tripLabel(trip) {
  const first = trip.media[0].day, last = trip.media.at(-1).day;
  return shortDate(first) + (first === last ? '' : ' – ' + shortDate(last));
}

function toggleReport(open) {
  if (open) { pausePlayback(); toggleCache(false); }
  el('travel').hidden = !open;
  el('summary').setAttribute('aria-expanded', String(open));
}

function listTrips() {
  const end = Math.min(shown + 20, report.trips.length);
  for (; shown < end; shown++) {
    const i = shown, trip = report.trips[i];
    const row = document.createElement('button');
    row.setAttribute('aria-pressed', String(i === tripIndex));
    const title = document.createElement('strong');
    title.textContent = tripLabel(trip);
    const desc = document.createElement('small');
    const places = [...new Set(trip.stops.map(it => it.city).filter(Boolean))];
    const count = format(trip.stops.length);
    const km = format(Math.round(trip.km * 10) / 10);
    desc.textContent = [places.slice(0, 2).join(' → '), t(count + ' điểm', count + ' stops'), km + ' km'].filter(Boolean).join(' · ');
    row.append(title, desc);
    row.onclick = () => {
      tripIndex = i;
      toggleReport(false);
      displaySelection({ fitBounds: true });
    };
    el('choices').append(row);
  }
  el('more').hidden = shown >= report.trips.length;
}

function updateReport() {
  const active = tripEnabled && !!report?.trips.length;
  el('summary').hidden = !tripEnabled;
  if (!tripEnabled) { toggleReport(false); return; }
  const trip = report.trips[tripIndex];
  el('summaryText').textContent = t('Thống kê', 'Stats') + ' · ' +
    (active ? t('Chuyến ', 'Trip ') + (tripIndex + 1) + '/' + report.trips.length + ' · ' + tripLabel(trip)
      : t('Chưa có chuyến', 'No trips'));
  el('travelTitle').textContent = t('Thống kê trong kỳ', 'Travel in selected period');
  el('dismiss').title = t('Đóng', 'Close');
  el('totals').replaceChildren();
  for (const [value, label] of [[report.countries, t('Quốc gia', 'Countries')],
    [report.ranking.length, t('Tỉnh/thành', 'Regions')], [report.days, t('Ngày chụp', 'Days')]]) {
    const cell = document.createElement('div');
    const n = document.createElement('strong');
    n.textContent = format(value);
    const caption = document.createElement('span');
    caption.append(toolIcon(['globe', 'city', 'calendar'][el('totals').childElementCount]), label);
    cell.append(n, caption);
    el('totals').append(cell);
  }
  el('ranking').replaceChildren();
  el('frequent').textContent = report.ranking.length ? t('Nhiều ngày chụp nhất', 'Most days photographed')
    : t('Chưa có tên tỉnh/thành', 'No region names available');
  for (const loc of report.ranking.slice(0, 3)) {
    const row = document.createElement('div');
    const name = document.createElement('span'), count = document.createElement('small');
    name.textContent = loc.name;
    count.textContent = format(loc.days.size) + t(' ngày', ' days');
    row.append(toolIcon('pin'), name, count);
    el('ranking').append(row);
  }
  el('gapText').textContent = t('Tách chuyến nếu cách quá', 'Split after a gap of');
  for (const option of el('gap').options) option.textContent = option.value + t(' giờ', ' h');
  el('rules').textContent = t(
    'Tách chuyến nếu hai lần chụp cách nhau ít nhất 24 giờ và 300 km. Gộp các điểm liên tiếp cách nhau dưới 75 m. Khoảng cách tính theo đường thẳng.',
    'Also split at 24 h and 300 km. Consecutive locations under 75 m are merged. Distances are straight-line estimates.');
  const missing = filtered.length - report.dated;
  if (missing) el('rules').textContent += t(' Bỏ qua ' + format(missing) + ' mục thiếu ngày chụp.',
    ' Skipped ' + format(missing) + ' items without capture dates.');
  el('tripCount').textContent = format(report.trips.length) + t(' chuyến · Mới nhất trước', ' trips · Newest first');
  el('more').textContent = t('Xem thêm', 'Show more');
  el('choices').replaceChildren();
  shown = 0;
  listTrips();
}

function playbackLabel() {
  const replay = stopIndex === stops.length - 1;
  const label = timer ? t('Tạm dừng', 'Pause') : replay ? t('Phát lại', 'Replay') : t('Phát hành trình', 'Play journey');
  el('play').textContent = timer ? 'Ⅱ' : replay ? '↻' : '▶';
  el('play').title = label;
  el('play').setAttribute('aria-label', label);
  el('speed').title = t('Tốc độ phát', 'Playback speed');
  el('speed').textContent = speed + '×';
}

function pausePlayback() {
  clearTimeout(timer);
  timer = null;
  playbackLabel();
}

function scheduleStep() {
  clearTimeout(timer);
  if (stopIndex >= stops.length - 1) return pausePlayback();
  timer = setTimeout(() => {
    stopIndex++;
    showStop(true);
    scheduleStep();
  }, 3500 / speed);
  playbackLabel();
}

function setupPlayback() {
  el('play').onclick = () => {
    if (timer) return pausePlayback();
    if (stopIndex === stops.length - 1) stopIndex = 0;
    showStop(true);
    scheduleStep();
  };
  el('speed').onclick = () => {
    speed = speed === 1 ? 2 : speed === 2 ? 0.5 : 1;
    if (timer) scheduleStep();
    playbackLabel();
  };
  el('stopPhoto').onclick = () => {
    pausePlayback();
    const stop = stops[stopIndex];
    openPhoto(stop.previewId ?? stop.id);
  };
  el('summary').onclick = () => toggleReport(el('travel').hidden);
  el('dismiss').onclick = () => toggleReport(false);
  el('more').onclick = listTrips;
  el('gap').onchange = () => {
    try { localStorage.setItem('lvTripHours', el('gap').value); } catch {}
    renderItems({ fitBounds: true });
  };
  try { const hours = localStorage.getItem('lvTripHours'); if (['24','72','168'].includes(hours)) el('gap').value = hours; } catch {}
  document.addEventListener('pointerdown', e => {
    if (!el('travel').hidden && !e.target.closest('#travel, #summary, #journey, #actions')) toggleReport(false);
    if (timer && !el('journey').contains(e.target)) pausePlayback();
  });
  el('journey').addEventListener('click', () => toggleReport(false));
  el('actions').addEventListener('click', () => toggleReport(false));
  document.addEventListener('visibilitychange', () => { if (document.hidden) pausePlayback(); });
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape') { pausePlayback(); toggleReport(false); }
  });
  window.chrome?.webview?.addEventListener?.('message', e => {
    if (e.data.type === 'pauseJourney') pausePlayback();
  });
}

function showStop(center = false) {
  stopMarker?.remove();
  stopMarker = null;
  el('journey').hidden = !tripEnabled || stops.length < 2;
  if (el('journey').hidden || !map) return;
  const it = stops[stopIndex];
  const day = shortDate(it.day);
  el('playProgress').max = stops.length;
  el('playProgress').value = stopIndex + 1;
  playbackLabel();
  const photo = el('stopPhoto');
  photo.hidden = !it.thumb;
  photo.title = t('Mở ảnh tại điểm này', 'Open stop photo');
  if (it.thumb) {
    const image = photo.firstElementChild;
    image.onerror = () => { photo.hidden = true; };
    image.src = 'https://localvault.thumbs/' + it.thumb.split('/').map(encodeURIComponent).join('/');
  }
  el('stopTitle').textContent = t('Điểm ', 'Stop ') + format(stopIndex + 1) + '/' + format(stops.length) + ' · ' + day;
  el('stopDetail').textContent = it.place || it.name || t('Vị trí GPS', 'GPS location');
  el('prevStop').disabled = stopIndex === 0;
  el('nextStop').disabled = stopIndex === stops.length - 1;
  if (center) {
    if (raster() || matchMedia('(prefers-reduced-motion: reduce)').matches) move(it.lng, it.lat, Math.max(zoom(), 14));
    else map.flyTo({ center: [it.lng, it.lat], zoom: Math.max(map.getZoom(), 13), duration: 1050 / speed });
  }
  if (raster()) {
    stopMarker = L.circleMarker([it.lat, it.lng], { radius: 8, color: 'white', fillColor: '#d63855', fillOpacity: 1 }).addTo(map);
  } else {
    const dot = document.createElement('div');
    dot.className = 'stopDot';
    stopMarker = new maplibregl.Marker({ element: dot }).setLngLat([it.lng, it.lat]).addTo(map);
  }
}

function syncRoute() {
  routeLayer?.remove();
  routeLayer = null;
  showStop();
  if (!map) return;
  const draw = tripEnabled && stops.length >= 2;
  if (raster()) {
    if (draw) routeLayer = L.polyline(stops.map(it => [it.lat, it.lng]), { color: '#643de5', weight: 4, dashArray: '8 5' }).addTo(map);
    return;
  }
  if (!styleReady) return;
  if (map.getSource('journey')) {
    map.removeLayer('trip-line');
    map.removeLayer('trip-border');
    map.removeSource('journey');
  }
  if (!draw) return;
  map.addSource('journey', { type: 'geojson', data: {
    type: 'Feature', properties: {}, geometry: { type: 'LineString', coordinates: stops.map(it => [it.lng, it.lat]) }
  } });
  map.addLayer({ id: 'trip-border', type: 'line', source: 'journey',
    paint: { 'line-color': '#fff', 'line-width': 7, 'line-opacity': .85 } });
  map.addLayer({ id: 'trip-line', type: 'line', source: 'journey',
    paint: { 'line-color': '#643de5', 'line-width': 4, 'line-dasharray': [2, 1] } });
}

function setTrip(enabled) {
  tripEnabled = enabled;
  el('trip').setAttribute('aria-pressed', String(enabled));
  renderItems({ fitBounds: true });
  toggleReport(enabled);
}

function setupJourney() {
  setupDates();
  setupPlayback();
  el('trip').onclick = () => {
    if (heatEnabled) { heatEnabled = false; syncHeat(); }
    setTrip(!tripEnabled);
  };
  el('prevStop').onclick = () => { pausePlayback(); stopIndex--; showStop(true); };
  el('nextStop').onclick = () => { pausePlayback(); stopIndex++; showStop(true); };
}
