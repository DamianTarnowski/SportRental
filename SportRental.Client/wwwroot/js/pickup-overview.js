// Optional geographic context for the local demo or unavailable street tiles.
// No external requests or device coordinates are used to draw this layer.
(() => {
    const priority = ['Warszawa', 'Kraków', 'Gdańsk', 'Wrocław', 'Poznań', 'Lublin',
        'Szczecin', 'Białystok', 'Łódź', 'Katowice', 'Bydgoszcz', 'Olsztyn', 'Rzeszów'];

    function placeLabels(map, view, cities) {
        const labels = L.layerGroup().addTo(map);
        const rank = name => {
            const index = priority.indexOf(name);
            return index < 0 ? priority.length : index;
        };
        const sorted = [...cities].sort((a, b) => rank(a[0]) - rank(b[0]));
        view.placeCities = used => {
            labels.clearLayers();
            const size = map.getSize();
            for (const [name, lat, lon] of sorted) {
                const xy = map.latLngToContainerPoint([lat, lon]);
                const width = Math.ceil(8 * name.length) + 13;
                if (xy.y < 14 || xy.y > size.y - 14 || xy.x < 6 || xy.x > size.x - 6) continue;
                for (const left of [false, true]) {
                    const x = left ? xy.x - width : xy.x;
                    if (x < 4 || x + width > size.x - 4) continue;
                    const rect = L.bounds([x - 3, xy.y - 12], [x + width + 3, xy.y + 12]);
                    if (used.some(taken => rect.intersects(taken))) continue;
                    const text = document.createElement('span');
                    text.textContent = name;
                    text.setAttribute('aria-hidden', 'true');
                    const icon = L.divIcon({
                        className: 'map-place' + (left ? ' label-left' : ''), html: text,
                        iconAnchor: [left ? width - 3 : 3, 10], iconSize: [width, 20]
                    });
                    L.marker([lat, lon], { icon, interactive: false, keyboard: false, pane: 'pickup-labels' }).addTo(labels);
                    used.push(rect);
                    break;
                }
            }
        };
        view.updateLabels();
        return () => {
            view.placeCities = null;
            labels.remove();
        };
    }

    window.leafletMap.paintOverview = (view, data) => {
        const map = view.map;
        const drawing = map.createPane('pickup-reference');
        drawing.style.zIndex = '240';
        drawing.style.pointerEvents = 'none';
        const text = map.createPane('pickup-labels');
        text.style.zIndex = '260';
        text.style.pointerEvents = 'none';
        const renderer = L.svg({ pane: 'pickup-reference', padding: .3 });
        const base = { renderer, interactive: false, smoothFactor: .6 };
        const land = { ...base, fillOpacity: 1, weight: 1, color: '#cdd5cb', fillColor: '#edf0e7' };
        L.polygon(data.land.map(ring => [ring]), land).addTo(map);
        L.polygon(data.poland, { ...land, weight: 1.8, color: '#939e94', fillColor: '#fffdf5' }).addTo(map);
        L.polyline(data.regions, { ...base, weight: 1, dashArray: '3 3', color: '#bbbfb5' }).addTo(map);
        L.polygon(data.lakes.map(ring => [ring]), { ...base, stroke: false, fillColor: '#a3d8e6', fillOpacity: 1 }).addTo(map);
        L.polyline(data.rivers, { ...base, weight: 1.6, color: '#88c9dd' }).addTo(map);
        const detach = placeLabels(map, view, data.cities);
        map.attributionControl.addAttribution('<a href="https://www.naturalearthdata.com/">Natural Earth</a>');
        return detach;
    };
})();
