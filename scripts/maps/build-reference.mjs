// Rebuild the small optional overview from a local Natural Earth v5.1.2
// geojson directory. Run with Node.js 22+ (no dependency installation).
// The source archive is public domain. See doc/OFFLINE_MAP.md.
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { createHash } from 'node:crypto';
import { strict as assert } from 'node:assert';

const [, , source, target] = process.argv;
assert(source && target, 'Expected a source directory and a destination JSON file.');

const input = {
    admin_0_countries: '239eec57ac17f100a11e2536cffc56752c318b50ae765b0918ff7aab4ce8f255',
    admin_1_states_provinces_lines: '1a1f30ccaaf4cc9c4bde34266f0b8cbb955d3a4cf254b756912255f2ec7c75b6',
    lakes: '2d036f53dedec578001c5c30c2959ee7d4eebc1306900fa4367c49929ec8f2d9',
    populated_places_simple: 'fd3fa867a320cbd5c5b6bb5bc550afeec2939fb2cef688e508007282a55ac42f',
    rivers_lake_centerlines: 'bb854a900ecbd3b408df46d5e16e3e0f974ba55993f9d8b5c26e855273c0905a'
};

function features(layer) {
    const data = readFileSync(join(source, 'ne_10m_' + layer + '.geojson'));
    assert.equal(createHash('sha256').update(data).digest('hex'), input[layer], layer);
    return JSON.parse(data).features;
}

// All shapes use the same clipping rectangle. Coordinates in the output
// are [latitude, longitude] pairs suitable for L.polyline and L.polygon.
const west = 7, east = 32, south = 45, north = 59;
const inside = ([x, y]) => x >= west && x <= east && y >= south && y <= north;
const round = ([x, y]) => [+y.toFixed(4), +x.toFixed(4)];
function clipped(ring) {
    for (const [axis, edge, sign] of [[0, west, 1], [1, south, 1], [0, east, -1], [1, north, -1]]) {
        const kept = [];
        let a = ring.at(-1);
        for (const b of ring) {
            const before = (a[axis] - edge) * sign >= 0;
            const after = (b[axis] - edge) * sign >= 0;
            if (before !== after) {
                const f = (edge - a[axis]) / (b[axis] - a[axis]);
                kept.push([a[0] + (b[0] - a[0]) * f, a[1] + (b[1] - a[1]) * f]);
            }
            if (after) kept.push(b);
            a = b;
        }
        ring = kept;
    }
    return ring;
}

// Douglas–Peucker simplification in source degrees. This is a national
// overview. Do not use the generalized geometry for measuring distances.
function simplify(line, tolerance) {
    const result = [];
    function part(first, last) {
        const [x, y] = line[first];
        const dx = line[last][0] - x, dy = line[last][1] - y;
        const length = dx * dx + dy * dy;
        let error = tolerance * tolerance, split = -1;
        for (let i = first + 1; i < last; ++i) {
            const u = line[i][0] - x, v = line[i][1] - y;
            const t = length === 0 ? 0 : Math.max(0, Math.min(1, (u * dx + v * dy) / length));
            const delta = (u - t * dx) ** 2 + (v - t * dy) ** 2;
            if (delta > error) { error = delta; split = i; }
        }
        if (split < 0) result.push(round(line[first]));
        else { part(first, split); part(split, last); }
    }
    part(0, line.length - 1);
    result.push(round(line.at(-1)));
    return result;
}

const map = { land: [], poland: [], regions: [], rivers: [], lakes: [], cities: [] };
function polygons(feature, target, tolerance) {
    const { type, coordinates } = feature.geometry;
    const polygons = type === 'MultiPolygon' ? coordinates : [coordinates];
    for (const [outer] of polygons) {
        if (!outer?.some(inside)) continue;
        const ring = clipped(outer);
        if (ring.length < 3) continue;
        const contour = simplify(ring, tolerance);
        if (contour.length >= 4) target.push(contour);
    }
}

function lines(feature, target, tolerance) {
    const { type, coordinates } = feature.geometry;
    for (const line of type === 'MultiLineString' ? coordinates : [coordinates]) {
        let run = [];
        for (const point of line) {
            if (inside(point)) run.push(point);
            else {
                if (run.length > 1) target.push(simplify(run, tolerance));
                run = [];
            }
        }
        if (run.length > 1) target.push(simplify(run, tolerance));
    }
}

for (const f of features('admin_0_countries')) {
    if (f.properties.ADM0_A3 === 'POL') polygons(f, map.poland, .008);
    else polygons(f, map.land, .032);
}
for (const f of features('admin_1_states_provinces_lines'))
    if (f.properties.ADM0_A3 === 'POL') lines(f, map.regions, .012);
for (const f of features('rivers_lake_centerlines'))
    if (f.properties.scalerank <= 8) lines(f, map.rivers, .018);
for (const f of features('lakes')) polygons(f, map.lakes, .012);
for (const f of features('populated_places_simple')) {
    if (f.properties.adm0_a3 !== 'POL') continue;
    const name = f.properties.name === 'Warsaw' ? 'Warszawa' : f.properties.name;
    map.cities.push([name, ...round(f.geometry.coordinates)]);
}

assert.equal(map.cities.length, 24);
assert.equal(map.poland.length, 1);
assert.ok(map.regions.length >= 30 && map.rivers.length > 4 && map.lakes.length > 5);
const result = '{\n' + Object.entries(map)
    .map(([key, entries]) => '  "' + key + '":[\n    ' + entries.map(row => JSON.stringify(row)).join(',\n    ') + '\n  ]')
    .join(',\n') + '\n}\n';
assert.deepEqual(JSON.parse(result), map);
writeFileSync(target, result);
console.log('Reference map, bytes:', Buffer.byteLength(result));
