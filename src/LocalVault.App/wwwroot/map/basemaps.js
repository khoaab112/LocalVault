'use strict';

const tilted = name => name === '3d';
const relief = name => name === 'satellite' || name === 'terrain';

// Land, water, forest, grass, buildings, local streets, main roads, labels.
const palettes = {
  nature:   'f5f1dc 75c8cf 6ba981 add398 e6dfcc fffced e8aa67 254b40',
  pastel:   'fff3f0 a9d6ed 9cd6c1 c5e9d4 edcddc fffdf8 f4a29c 654c70',
  roads:    'f4f3ee a4cde4 c7dfc7 e0eacf e8e5e1 ffffff ffad27 343f53',
  terrain:  'f1ecd8 73b7d2 89b68e c5d6a3 d9d1b6 fffdf2 cf9459 384736'
};

function paintBase(base, name) {
  if (!palettes[name] && name !== 'satellite') return base;
  const satellite = name === 'satellite';
  const [land, water, forest, grass, building, street, main, ink] =
    (palettes[name] || palettes.terrain).split(' ').map(hex => '#' + hex);
  const quiet = ['nature', 'terrain'].includes(name);
  const layers = [];
  for (const layer of base.layers) {
    const { id, type } = layer;
    if (type === 'raster' || id === 'road_area_pattern') continue;
    if (satellite && !/^label_|^water_name/.test(id)) continue;
    if (quiet && /^(poi|highway-shield|road_shield|road_one_way|airport)/.test(id)) continue;
    if (type === 'fill-extrusion') continue;
    const paint = layer.paint ??= {};
    if (type === 'background') paint['background-color'] = land;
    if (type === 'fill') {
      const color = id.includes('water') ? water : /wood|park/.test(id) ? forest
        : /grass|pitch|wetland|cemetery/.test(id) ? grass
        : /building|aeroway/.test(id) ? building : land;
      paint['fill-color'] = paint['fill-outline-color'] = color;
    }
    if (type === 'line') {
      const major = /trunk|motorway|secondary/.test(id);
      paint['line-color'] = id.startsWith('water') ? water : id.startsWith('park') ? forest
        : /boundary|rail/.test(id) ? ink : id.includes('casing') ? (name === 'roads' ? '#b4ad9f' : building)
        : name === 'roads' && id.includes('motorway') ? '#ee6743' : major ? main : street;
      if (/boundary|rail/.test(id)) paint['line-opacity'] = .42;
      if (quiet && !major && /^(road|bridge|tunnel)/.test(id)) paint['line-opacity'] = .6;
    }
    if (type === 'symbol' && layer.layout?.['text-field']) {
      paint['text-color'] = satellite ? '#ffffff' : ink;
      paint['text-halo-color'] = satellite ? '#132533' : land;
      paint['text-halo-width'] = satellite ? 1.6 : 1.2;
    }
    layers.push(layer);
  }
  if (relief(name)) {
    const url = 'https://tiles.mapterhorn.com/' + (satellite ? 'imagery/' : '') + '{z}/{x}/{y}.webp';
    base.sources.mapterhorn = {
      type: satellite ? 'raster' : 'raster-dem', tiles: [url], tileSize: 512, maxzoom: 12,
      ...(satellite ? {} : { encoding: 'terrarium' })
    };
    if (satellite) layers.unshift({ id: 'imagery', type: 'raster', source: 'mapterhorn' });
    else layers.splice(layers.findIndex(l => l.id === 'water'), 0, {
      id: 'relief', type: 'hillshade', source: 'mapterhorn',
      paint: { 'hillshade-exaggeration': .72, 'hillshade-shadow-color': '#493d32',
        'hillshade-highlight-color': '#fffde5', 'hillshade-accent-color': '#665538' }
    });
  }
  return { ...base, layers };
}
