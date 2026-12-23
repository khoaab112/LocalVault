const test = require('node:test');
const assert = require('node:assert/strict');
const { analyzeTravel, distanceKm } = require('../src/LocalVault.App/wwwroot/map/travel.js');
const photo = (id, hour, lng, city = 'Đà Nẵng') => ({
  id, taken: hour * 3600000, day: Math.floor(hour / 24) + 1, city, country: 'Việt Nam', lat: 16, lng
});

test('split by elapsed time, order newest trips first and ignore missing capture dates', () => {
  const list = [photo(4, 90, 108.3), photo(2, 2, 108.2), photo(3, 88, 108), photo(1, 1, 108), { taken: null }];
  const report = analyzeTravel(list, 72);
  assert.deepEqual(report.trips.map(t => t.media.map(it => it.id)), [[3,4],[1,2]]);
  assert.equal(report.dated, 4);
  assert.equal(report.days, 2);
  assert.equal(report.countries, 1);
  assert.equal(report.ranking[0].days.size, 2);
  assert.equal(analyzeTravel(list, 168).trips.length, 1);
});
test('distance splits only with a long enough gap and excludes isolated stops', () => {
  const list = [photo(1, 0, 108), photo(2, 24, 112), photo(3, 25, 112.1)];
  assert.deepEqual(analyzeTravel(list, 72).trips[0].media.map(it => it.id), [2,3]);
  assert.equal(analyzeTravel([photo(1, 0, 108), photo(2, 1, 112)], 72).trips.length, 1);
  assert.equal(analyzeTravel([], 72).trips.length, 0);
});
test('GPS drift retains media, repeat visits count and distances use kilometers', () => {
  const list = [photo(1, 1, 108), photo(2, 2, 108.0001), photo(3, 3, 109, 'Huế'), photo(4, 4, 108)];
  const report = analyzeTravel(list, 72);
  assert.equal(report.ranking.length, 2);
  assert.equal(report.trips[0].media.length, 4);
  assert.equal(report.trips[0].stops.length, 3);
  assert.ok(Math.abs(report.trips[0].km - 214) < 1);
  assert.ok(distanceKm(photo(1, 0, 179.99), photo(2, 1, -179.99)) < 3);
});

test('group districts by region and country and deduplicate days across districts', () => {
  const places = [
    ['Bắc Từ Liêm', 'Hà Nội, Việt Nam'],
    ['Nam Từ Liêm', 'Hà Nội, Việt Nam'],
    ['Hà Nội', 'Việt Nam'],
    ['Phúc Thọ', 'Hà Nội, Việt Nam'],
    ['Việt Trì', 'Phú Thọ, Việt Nam'],
    ['Bangkok', 'Thái Lan']
  ];
  const report = analyzeTravel(places.map(([city, country], i) => ({
    ...photo(i, i * 12, 105, city), country, place: city + ', ' + country
  })), 72);
  assert.equal(report.countries, 2);
  assert.equal(report.ranking.length, 3);
  assert.equal(report.days, 3);
  assert.equal(report.ranking[0].name, 'Hà Nội, Việt Nam');
  assert.equal(report.ranking[0].days.size, 2);
  assert.equal(report.ranking[0].count, 4);
});
