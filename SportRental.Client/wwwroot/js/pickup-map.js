// Loaded on the public pickup map only. Keep the Leaflet instance and all
// callbacks attached to the component that mounted the current container.
(() => {
    const api = window.leafletMap;
    const active = (id, owner) => (!owner || api.owners[id] === owner) ? api.views[id] : null;
    const current = view => api.views[view.id] === view && view.map.getContainer().isConnected;
    const notify = (view, method, ...args) => {
        if (current(view)) view.reference?.invokeMethodAsync(method, ...args).catch(() => {});
    };

    function element(tag, className, text) {
        const node = document.createElement(tag);
        node.className = className;
        if (text != null) node.textContent = text;
        return node;
    }

    function mount(id, container, lat, lon, zoom, reference, owner) {
        // A list action can follow a zoom key immediately. Keep camera changes
        // synchronous so an older zoom cannot finish over the new selection.
        const map = L.map(container, {
            zoomSnap: 0.25, minZoom: 2, zoomAnimation: false, markerZoomAnimation: false, fadeAnimation: false
        }).setView([lat, lon], zoom);
        const group = L.featureGroup().addTo(map);
        const view = {
            id, map, group, reference, owner, initial: { lat, lon, zoom }, revision: 0,
            locations: [], selected: null, pending: null, user: null, circle: null, positionToken: null,
            fitting: false, lastZoom: null, popup: false
        };
        api.maps[id] = map;
        api.views[id] = view;
        api.shopMarkerGroups[id] = group;
        view.updateLabels = () => {
            if (view.frame != null) return;
            view.frame = requestAnimationFrame(() => {
                view.frame = null;
                if (current(view)) layoutPrices(view);
            });
        };
        map.on('moveend resize', view.updateLabels);
        installTiles(view);
        map.on('popupopen', event => { view.popup = event.popup; });
        map.on('popupclose', () => { view.popup = null; });
        map.on('preclick', () => { view.closingPopup = view.popup; });
        map.on('click', event => {
            if (!current(view) || view.closingPopup) return;
            const position = event.latlng.wrap();
            setPosition(view, position.lat, position.lng, true);
        });
        map.on('zoomend', () => {
            if (!current(view) || view.fitting || view.lastZoom === map.getZoom()) return;
            view.autoFit = false;
            drawGroups(view, true);
        });
        let width = container.clientWidth, height = container.clientHeight;
        view.resize = new ResizeObserver(() => {
            if (!current(view) || !container.clientWidth || !container.clientHeight) return;
            if (width === container.clientWidth && height === container.clientHeight) return;
            width = container.clientWidth;
            height = container.clientHeight;
            map.invalidateSize({ animate: false });
            if (!view.popup && view.autoFit) {
                fit(view);
                return;
            }
            const sizing = popupSize(map);
            view.group.eachLayer(marker => Object.assign(marker.getPopup().options, sizing));
            if (view.popup) {
                const open = view.popup;
                const focus = open.getElement()?.contains(document.activeElement);
                open.update();
                if (focus) focusPopup(open);
            }
        });
        view.resize.observe(container);
        view.removal = new MutationObserver(() => {
            if (!container.isConnected) api.destroyMap(id, owner);
        });
        view.removal.observe(document.body, { childList: true, subtree: true });
        map.on('dragstart', () => { view.autoFit = false; });
    }

    function installTiles(view) {
        const { map } = view;
        const overview = async fallback => {
            if (!current(view) || view.overview) return;
            view.overview = true;
            const note = element('div', 'map-detail-note', 'Schemat Polski · bez ulic');
            note.setAttribute('role', 'status');
            map.getContainer().append(note);
            view.cleanup = () => note.remove();
            // The local tile still gives a scale grid if the outline fails.
            L.tileLayer('images/map-tile-offline.svg', { maxZoom: 19 }).addTo(map);
            try {
                const data = await window.srAssets.pickupOverview();
                if (!current(view)) return;
                const detach = api.paintOverview(view, data);
                if (fallback) note.textContent = 'Mapa ulic niedostępna · schemat Polski';
                view.cleanup = () => { detach(); note.remove(); };
            } catch {
                if (current(view)) note.textContent = 'Bez podkładu · tylko punkty';
            }
            if (current(view) && !view.popup && view.autoFit) fit(view);
        };
        if (window.__rsOfflineTiles) {
            void overview(false);
            return;
        }
        let loaded = false, missing = false;
        const street = L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png', {
            maxZoom: 19,
            attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'
        });
        street.on('tileload', () => { loaded = true; });
        street.on('tileerror', () => { missing = true; });
        // A small viewport can contain only one or two tiles. Let the whole
        // batch finish before concluding that there is no street background.
        street.on('load', () => {
            if (loaded || !missing) return;
            // Leaflet still touches the layer's map after firing "load".
            // Do not remove it inside the final tile's completion handler.
            queueMicrotask(() => {
                if (loaded || !current(view) || !map.hasLayer(street)) return;
                street.remove();
                void overview(true);
            });
        });
        street.addTo(map);
    }

    function setPosition(view, lat, lon, save) {
        if (!current(view)) return;
        view.pending = null;
        if (!api.valid(lat, lon)) {
            notify(view, 'OnGeolocationError', 'invalid', view.positionToken);
            return;
        }
        if (!view.user) {
            const icon = L.divIcon({
                className: 'user-location-marker',
                html: element('span', 'position-pin'), iconSize: [30, 30], iconAnchor: [15, 30], popupAnchor: [0, -30]
            });
            const label = 'Twoja lokalizacja';
            view.user = L.marker([lat, lon], { icon, draggable: true, title: label, alt: label, zIndexOffset: 500 })
                .addTo(view.map).bindPopup(element('strong', 'position-label', label));
            view.user.getElement()?.setAttribute('aria-label', label);
            view.user.on('popupopen', () => decoratePopup(view.user, label, true));
            view.user.on('dragend', event => {
                const pos = event.target.getLatLng().wrap();
                setPosition(view, pos.lat, pos.lng, true);
            });
        } else {
            view.user.setLatLng([lat, lon]);
        }
        view.circle?.setLatLng([lat, lon]);
        view.updateLabels?.();
        if (!save) return;
        try { localStorage.setItem('userLocation', JSON.stringify({ lat, lon, timestamp: Date.now() })); }
        catch { /* No storage is required for this session. */ }
        notify(view, 'OnUserLocationChanged', lat, lon, view.positionToken);
    }

    function restoreUserLocation(id, owner) {
        const view = active(id, owner);
        if (!view || view.user || view.pending) return null;
        const saved = api.getUserLocation();
        if (saved) setPosition(view, saved.lat, saved.lon, false);
        return saved;
    }

    function requestGeolocation(id, owner) {
        const view = active(id, owner);
        if (!view) return;
        const pending = view.pending = Symbol();
        const fail = () => {
            if (!current(view) || view.pending !== pending) return;
            view.pending = null;
            notify(view, 'OnGeolocationError', 'unavailable', view.positionToken);
        };
        try {
            if (!navigator.geolocation) return fail();
            navigator.geolocation.getCurrentPosition(position => {
                if (current(view) && view.pending === pending)
                    setPosition(view, position.coords.latitude, position.coords.longitude, true);
            }, fail, { enableHighAccuracy: true, timeout: 10000 });
        } catch { fail(); }
    }

    function clearUserLocation(id, token, owner) {
        if (owner && api.owners[id] !== owner) return;
        const view = active(id, owner);
        if (view) {
            view.positionToken = token;
            view.pending = null;
            view.user?.remove();
            view.circle?.remove();
            view.user = view.circle = null;
            view.updateLabels?.();
        }
        try { localStorage.removeItem('userLocation'); } catch { /* The visible position was cleared. */ }
    }

    function centerMap(id, lat, lon, zoom, owner) {
        const view = active(id, owner);
        if (!view || !api.valid(lat, lon)) return;
        view.autoFit = false;
        view.map.stop().setView([lat, lon], zoom, { animate: false });
    }

    function fit(view) {
        const { map, circle, user, locations } = view;
        const bounds = circle ? circle.getBounds() : L.latLngBounds(locations.map(p => [p.lat, p.lon]));
        if (view.overview && !circle && !user &&
            locations.every(p => p.lat >= 48.8 && p.lat <= 55.1 && p.lon >= 13.8 && p.lon <= 24.4))
            bounds.extend([[48.9, 14.1], [54.9, 24.2]]);
        if (user) bounds.extend(user.getLatLng());
        view.fitting = true;
        map.stop();
        if (bounds.isValid()) {
            const padding = view.overview && !circle && !user ? [20, 33] : [38, 48];
            map.fitBounds(bounds, { padding, maxZoom: circle ? 16 : 11, animate: false });
        } else {
            const { lat, lon, zoom } = view.initial;
            map.setView([lat, lon], zoom, { animate: false });
        }
        view.fitting = false;
        view.autoFit = true;
        drawGroups(view);
    }

    function addShopMarkers(id, locations, owner, options = {}) {
        const view = active(id, owner);
        if (!view || (options.revision != null && options.revision <= view.revision)) return;
        view.revision = options.revision ?? view.revision;
        view.selected = options.selected ? String(options.selected).toLowerCase() : null;
        view.locations = (locations || []).filter(p => api.valid(p.lat, p.lon));
        view.circle?.remove();
        view.circle = null;
        if (view.user && options.radius > 0) {
            view.circle = L.circle(view.user.getLatLng(), {
                radius: options.radius * 1000, interactive: false,
                color: '#243c79', fillColor: '#4462a3', fillOpacity: .10, weight: 2, dashArray: '5, 5'
            }).addTo(view.map);
        }
        fit(view);
    }

    // Work in world pixels so panning does not shuffle the groups. Only
    // adjacent cells can contain a pin within one icon width of the anchor.
    function clusters(view) {
        const grid = new Map(), result = [];
        const separation = 46;
        for (const point of view.locations) {
            const xy = view.map.project([point.lat, point.lon]);
            const x = Math.floor(xy.x / separation), y = Math.floor(xy.y / separation);
            let near;
            for (let dx = -1; dx <= 1 && !near; ++dx) {
                for (let dy = -1; dy <= 1 && !near; ++dy) {
                    const bucket = grid.get([x + dx, y + dy].join(','));
                    near = bucket?.find(other => xy.distanceTo(other.xy) < separation);
                }
            }
            if (near) {
                near.points.push(point);
            } else {
                const key = [x, y].join(',');
                const group = { xy, points: [point] };
                if (!grid.has(key)) grid.set(key, []);
                grid.get(key).push(group);
                result.push(group);
            }
        }
        return result;
    }

    function idOf(point) { return String(point.tenantId).toLowerCase(); }

    function offerLink(point) {
        const url = new URL('products', document.baseURI);
        if (point.offerPath?.startsWith('products?')) url.search = point.offerPath.slice('products'.length);
        else if (point.tenantId) url.searchParams.set('tenantId', point.tenantId);
        return url.href;
    }

    function selectPoint(view, point) {
        view.selected = idOf(point);
        for (const marker of view.group.getLayers()) {
            const selected = marker.options.points.some(row => idOf(row) === view.selected);
            marker.getElement()?.classList.toggle('is-current', selected);
        }
        notify(view, 'OnShopSelected', point.tenantId, view.revision);
    }

    function shopPopup(view, marker) {
        const points = marker.options.points;
        const chosen = points.find(p => idOf(p) === view.selected) || points[0];
        const popup = element('div', 'shop-popup');
        const details = element('div', 'shop-details');
        const show = point => {
            details.replaceChildren(element('strong', 'shop-popup-title', point.tenantName || 'Wypożyczalnia'));
            if (point.address) details.append(element('p', 'shop-address', point.address));
            if (point.phoneNumber) details.append(element('p', 'shop-phone', 'Tel. ' + point.phoneNumber));
            if (point.distance) details.append(element('p', 'shop-distance', point.distance + ' od Ciebie'));
            if (Number.isInteger(point.availableCount))
                details.append(element('p', 'shop-stock', 'Dostępność · ' + point.availableCount + ' z ' + point.productCount));
            if (point.price) details.append(element('strong', 'shop-price', point.price));
            const link = element('a', 'shop-popup-link', 'Zobacz ofertę');
            link.href = offerLink(point);
            details.append(link);
        };
        if (points.length > 1) {
            const select = element('select', 'shop-picker');
            select.setAttribute('aria-label', 'Wybierz wypożyczalnię w tym miejscu');
            for (const point of points) {
                const option = element('option', '', point.tenantName || 'Wypożyczalnia');
                option.value = idOf(point);
                option.selected = point === chosen;
                select.append(option);
            }
            select.addEventListener('change', () => {
                if (!current(view)) return;
                const point = points[select.selectedIndex];
                selectPoint(view, point);
                show(point);
                // The content factory runs again when Leaflet updates a popup.
                // Keep the selection and restore the keyboard position.
                marker.getPopup().update();
                marker.getPopup().getElement()?.querySelector('.shop-picker')?.focus({ preventScroll: true });
            });
            popup.append(element('span', 'shop-picker-label', 'Punkty obok siebie · ' + points.length), select);
        }
        popup.append(details);
        show(chosen);
        return popup;
    }

    // Give visible single-shop pins a price without covering a neighbour,
    // a map control or the selected user position. Cities get the remaining space.
    function layoutPrices(view) {
        const { map, group } = view;
        const size = map.getSize();
        const occupied = [L.bounds([0, 0], [52, 94]), L.bounds([0, size.y - 27], [size.x, size.y])];
        if (view.overview) occupied.push(L.bounds([size.x - 194, 0], [size.x, 45]));
        const reserve = marker => {
            const xy = map.latLngToContainerPoint(marker.getLatLng());
            occupied.push(L.bounds(xy.subtract([27, 27]), xy.add([27, 27])));
        };
        if (view.user) reserve(view.user);
        group.eachLayer(reserve);
        const width = 105, height = 43;
        let remaining = Math.min(20, Math.ceil(size.x * size.y / 20000));
        group.eachLayer(marker => {
            const badge = marker.getElement()?.querySelector('.shop-caption');
            if (!badge) return;
            badge.hidden = true;
            if (remaining === 0) return;
            const xy = map.latLngToContainerPoint(marker.getLatLng());
            if (xy.x < 10 || xy.y < 10 || xy.x > size.x - 10 || xy.y > size.y - 10) return;
            const right = [29, -21], left = [-width - 29, -21];
            const positions = xy.x < size.x / 2 ? [right, left] : [left, right];
            positions.push([-52, 30], [-52, -height - 29]);
            for (const [dx, dy] of positions) {
                const x = xy.x + dx, y = xy.y + dy;
                if (x < 6 || y < 5 || x + width > size.x - 6 || y + height > size.y - 5) continue;
                const rect = L.bounds([x, y], [x + width, y + height]);
                if (occupied.some(area => rect.intersects(area))) continue;
                badge.style.left = (20 + dx) + 'px';
                badge.style.top = (20 + dy) + 'px';
                badge.hidden = false;
                occupied.push(L.bounds([x - 4, y - 3], [x + width + 4, y + height + 3]));
                remaining--;
                break;
            }
        });
        view.placeCities?.(occupied);
    }

    function popupSize(map) {
        const size = map.getSize();
        return {
            minWidth: Math.max(100, Math.min(196, size.x - 78)),
            maxWidth: Math.max(110, Math.min(255, size.x - 70)),
            maxHeight: Math.max(110, size.y - 113)
        };
    }

    function focusPopup(popup) {
        const root = popup.getElement();
        const focus = root?.querySelector('.shop-picker, .shop-popup-link') ||
            root?.querySelector('.leaflet-popup-close-button');
        focus?.focus({ preventScroll: true });
    }

    function decoratePopup(marker, label, moveFocus) {
        const popup = marker.getPopup();
        const el = popup.getElement();
        el.setAttribute('role', 'dialog');
        el.setAttribute('aria-label', label);
        const close = el.querySelector('.leaflet-popup-close-button');
        const restore = () => marker.getElement()?.focus({ preventScroll: true });
        if (close) {
            close.setAttribute('aria-label', 'Zamknij');
            close.onclick = restore;
        }
        el.onkeydown = event => {
            if (event.key !== 'Escape') return;
            event.preventDefault();
            event.stopPropagation();
            marker.closePopup();
            restore();
        };
        if (moveFocus) focusPopup(popup);
    }

    function drawGroups(view, keepPopup = false) {
        const { map, group } = view;
        const open = view.popup?.getElement?.();
        const reopen = keepPopup && open?.querySelector('.shop-popup') ? view.selected : null;
        const focus = open?.contains(document.activeElement);
        let replacement;
        view.lastZoom = map.getZoom();
        group.clearLayers();
        for (const { points } of clusters(view)) {
            const first = points[0];
            const multiple = points.length > 1;
            const label = multiple ? 'Liczba wypożyczalni w pobliżu · ' + points.length :
                [first.tenantName || 'Wypożyczalnia', first.price].filter(Boolean).join(' · ');
            const pin = element('span', 'pickup-pin', multiple ? points.length : first.ordinal ?? 1);
            const state = points.every(p => p.availableCount === 0) ? ' is-full' : '';
            const icon = L.divIcon({
                className: 'shop-marker' + (multiple ? ' is-group' : '') + state, html: pin,
                iconSize: [40, 40], iconAnchor: [20, 20], popupAnchor: [0, -20]
            });
            const marker = L.marker([first.lat, first.lon], {
                icon, points, title: label, alt: label, riseOnHover: true,
                tenantId: idOf(first), autoPanOnFocus: true
            });
            marker.bindPopup(() => shopPopup(view, marker), {
                ...popupSize(map), autoPanPadding: [9, 12], closeButton: true
            });
            if (reopen && points.some(p => idOf(p) === reopen)) replacement = marker;
            marker.on('add', () => {
                const root = marker.getElement();
                root.setAttribute('aria-label', label);
                root.setAttribute('aria-haspopup', 'dialog');
                if (!multiple && first.badge && first.badge.length <= 18) {
                    const badge = element('span', 'shop-caption');
                    badge.hidden = true;
                    badge.setAttribute('aria-hidden', 'true');
                    if (first.city) badge.append(element('span', 'shop-caption-city', first.city));
                    badge.append(element('strong', 'shop-caption-price', first.badge));
                    root.append(badge);
                }
                root.classList.toggle('is-current', points.some(p => idOf(p) === view.selected));
            });
            marker.on('popupopen', () => {
                const selected = points.find(p => idOf(p) === view.selected) || first;
                selectPoint(view, selected);
                decoratePopup(marker, label, !view.restoring || view.restoringFocus);
            });
            group.addLayer(marker);
        }
        if (replacement) {
            view.restoring = true;
            view.restoringFocus = focus;
            replacement.openPopup();
            view.restoring = false;
        }
        view.updateLabels?.();
    }

    // Open a particular shop even when several share one address. After
    // zooming, find it in the new groups, not in the previous marker layer.
    function focusShopMarker(id, tenantId, lat, lon, zoom, owner) {
        const view = active(id, owner);
        const wanted = String(tenantId).toLowerCase();
        if (!view || !view.locations.some(p => idOf(p) === wanted)) return;
        const map = view.map;
        const container = map.getContainer();
        const rect = container.getBoundingClientRect();
        const header = document.querySelector('.sr-header')?.getBoundingClientRect();
        if (rect.top < (header?.bottom ?? 0) || rect.bottom > window.innerHeight)
            container.scrollIntoView({ block: 'center', behavior: 'instant' });

        map.closePopup();
        view.selected = wanted;
        centerMap(id, lat, lon, view.overview ? 8 : zoom, owner);
        const marker = view.group.getLayers().find(m => m.options.points.some(p => idOf(p) === wanted));
        if (!marker) return;
        marker.openPopup();
        const link = marker.getPopup().getElement()?.querySelector('.shop-popup-link');
        const scroller = link?.closest('.leaflet-popup-scrolled');
        if (scroller) scroller.scrollTop = scroller.scrollHeight;
        link?.focus({ preventScroll: true });
    }

    Object.assign(api, {
        mount, restoreUserLocation, requestGeolocation, clearUserLocation,
        addShopMarkers, focusShopMarker, centerMap
    });
})();
