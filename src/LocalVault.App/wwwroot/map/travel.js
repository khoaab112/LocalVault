'use strict';

// Capture times are milliseconds. Only differences are used, independent of epoch.
function distanceKm(a, b) {
  const rad = Math.PI / 180;
  const h = Math.sin((a.lat - b.lat) * rad / 2) ** 2 +
    Math.cos(a.lat * rad) * Math.cos(b.lat * rad) * Math.sin((a.lng - b.lng) * rad / 2) ** 2;
  return 12742 * Math.asin(Math.sqrt(Math.min(1, h)));
}

function analyzeTravel(media, gapHours) {
  const ordered = media.filter(it => Number.isFinite(it.taken))
    .sort((a, b) => a.taken - b.taken || a.id - b.id);
  const days = new Set(), countries = new Set(), regions = new Map();
  const trips = [];
  let group, last;
  function finish() {
    if (group?.stops.length >= 2) trips.push(group);
  }
  for (const item of ordered) {
    days.add(item.day);
    // OfflineGeocoderService stores "region, country" or just "country"
    // when the locality already names the region.
    const parts = (item.country || '').normalize().split(',').map(s => s.trim());
    const country = parts.pop();
    const region = parts.join(', ') || item.city?.normalize().trim();
    if (country) countries.add(country.toLowerCase());
    if (region) {
      const name = [region, country].filter(Boolean).join(', ');
      const key = name.toLowerCase();
      if (!regions.has(key)) regions.set(key, { name, days: new Set(), count: 0 });
      const location = regions.get(key);
      location.days.add(item.day);
      location.count++;
    }
    const hours = last ? (item.taken - last.taken) / 3600000 : 0;
    if (!last || hours > gapHours || (hours >= 24 && distanceKm(last, item) >= 300)) {
      finish();
      group = { media: [], stops: [], km: 0 };
    }
    group.media.push(item);
    const prev = group.stops.at(-1);
    const km = prev ? distanceKm(prev, item) : 0;
    // Ignore small GPS drift without discarding any photo in the group.
    if (!prev || km >= 0.075) {
      group.stops.push(item);
      group.km += km;
    } else if (!prev.thumb && item.thumb) {
      group.stops[group.stops.length - 1] = { ...prev, thumb: item.thumb, previewId: item.id };
    }
    last = item;
  }
  finish();
  const ranking = [...regions.values()].sort((a, b) => b.days.size - a.days.size || b.count - a.count);
  return { trips: trips.reverse(), days: days.size, countries: countries.size, ranking, dated: ordered.length };
}

if (typeof module !== 'undefined') module.exports = { analyzeTravel, distanceKm };
