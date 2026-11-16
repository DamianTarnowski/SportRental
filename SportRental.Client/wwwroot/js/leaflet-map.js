// Leaflet map interop for Blazor WASM
window.leafletMap = {
    maps: {},
    userMarkers: {},
    circles: {},
    shopMarkerGroups: {},
    dotNetRefs: {},
    leafletLoadPromise: null,

    // Leaflet is needed only on /map. Loading it here avoids a third-party
    // request and extra CSS/JS on every catalog, cart and account visit.
    ensureLeaflet: function () {
        if (window.L) {
            return Promise.resolve();
        }
        if (this.leafletLoadPromise) {
            return this.leafletLoadPromise;
        }

        this.leafletLoadPromise = new Promise((resolve, reject) => {
            if (!document.querySelector('link[data-rentspot-leaflet]')) {
                const stylesheet = document.createElement('link');
                stylesheet.rel = 'stylesheet';
                stylesheet.href = 'lib/leaflet/leaflet.css';
                stylesheet.dataset.rentspotLeaflet = 'true';
                document.head.appendChild(stylesheet);
            }

            const script = document.createElement('script');
            script.src = 'lib/leaflet/leaflet.js';
            script.dataset.rentspotLeaflet = 'true';
            script.onload = () => resolve();
            script.onerror = () => {
                this.leafletLoadPromise = null;
                script.remove();
                reject(new Error('Nie udało się załadować biblioteki mapy.'));
            };
            document.head.appendChild(script);
        });

        return this.leafletLoadPromise;
    },

    // Build popup content from DOM nodes so tenant-controlled fields are always
    // rendered as text. Passing an HTML template to Leaflet here would turn
    // stored company data (name/address/phone) into an XSS sink.
    createShopPopup: function (loc) {
        const popup = document.createElement('div');
        popup.style.cssText = 'min-width: 220px; font-family: system-ui, -apple-system, sans-serif;';

        const title = document.createElement('div');
        title.style.cssText = 'font-size: 15px; font-weight: 700; color: #1B2350; margin-bottom: 8px;';
        title.textContent = loc.tenantName || 'Wypożyczalnia';
        popup.appendChild(title);

        if (loc.distance) {
            const distance = document.createElement('div');
            distance.style.cssText = 'color: #1B2350; font-weight: 600; margin: 4px 0; font-size: 13px;';
            distance.textContent = `Odległość: ${loc.distance}`;
            popup.appendChild(distance);
        }

        if (loc.address) {
            const address = document.createElement('div');
            address.style.cssText = 'color: #475569; font-size: 13px; margin: 4px 0;';
            address.textContent = loc.address;
            popup.appendChild(address);
        }

        if (loc.phoneNumber) {
            const phone = document.createElement('div');
            phone.style.cssText = 'color: #475569; font-size: 13px;';
            phone.textContent = `Tel.: ${loc.phoneNumber}`;
            popup.appendChild(phone);
        }

        if (Number.isInteger(loc.productCount) && loc.productCount > 0) {
            const offer = document.createElement('div');
            offer.style.cssText = 'color: #8f2429; font-size: 13px; font-weight: 700; margin-top: 6px;';
            const lastTwoDigits = loc.productCount % 100;
            const productNoun = loc.productCount === 1
                ? 'produkt'
                : loc.productCount % 10 >= 2 && loc.productCount % 10 <= 4
                  && (lastTwoDigits < 12 || lastTwoDigits > 14)
                    ? 'produkty'
                    : 'produktów';
            offer.textContent = `${loc.productCount} ${productNoun} w katalogu`;
            popup.appendChild(offer);
        }

        const button = document.createElement('button');
        button.type = 'button';
        button.style.cssText = [
            'margin-top: 10px',
            'padding: 8px 16px',
            'width: 100%',
            'background: #C83645',
            'color: #ffffff',
            'border: none',
            'border-radius: 6px',
            'cursor: pointer',
            'font-weight: 600',
            'font-size: 13px',
            'transition: background 0.15s'
        ].join(';');
        button.textContent = 'Zobacz produkty →';
        button.addEventListener('click', () => this.goToProducts(loc.tenantId));
        popup.appendChild(button);

        return popup;
    },

    // Initialize map
    initMap: async function (mapId, centerLat, centerLon, zoom, dotNetRef) {
        await this.ensureLeaflet();
        console.log('Initializing map:', mapId);
        
        if (this.maps[mapId]) {
            this.destroyMap(mapId);
        }

        const map = L.map(mapId).setView([centerLat, centerLon], zoom);
        const tileUrl = window.__rsOfflineTiles
            ? 'images/map-tile-offline.svg'
            : 'https://{s}.tile.openstreetmap.org/{z}/{x}/{y}.png';

        L.tileLayer(tileUrl, {
            attribution: '&copy; OpenStreetMap',
            maxZoom: 19
        }).addTo(map);

        this.maps[mapId] = map;
        this.shopMarkerGroups[mapId] = L.layerGroup().addTo(map);
        this.dotNetRefs[mapId] = dotNetRef;

        // Allow user to click on map to set their location
        map.on('click', (e) => {
            this.setUserLocation(mapId, e.latlng.lat, e.latlng.lng, true);
        });

        return true;
    },

    // Set user location marker (from click or geolocation)
    setUserLocation: function (mapId, lat, lon, notifyBlazor) {
        const map = this.maps[mapId];
        if (!map) return;

        // Remove existing user marker
        if (this.userMarkers[mapId]) {
            map.removeLayer(this.userMarkers[mapId]);
        }

        // User location icon - Navy pin (matches Map.razor legend #1B2350)
        const userIcon = L.divIcon({
            className: 'user-location-marker',
            html: `<div style="position: relative;">
                <div style="width: 30px; height: 30px; background: #1B2350; 
                            border-radius: 50% 50% 50% 0; transform: rotate(-45deg);
                            border: 3px solid white; box-shadow: 0 3px 10px rgba(0,0,0,0.4);"></div>
                <div style="position: absolute; top: 9px; left: 9px; width: 12px; height: 12px; 
                            background: white; border-radius: 50%;"></div>
            </div>`,
            iconSize: [30, 30],
            iconAnchor: [15, 30],
            popupAnchor: [0, -30]
        });

        this.userMarkers[mapId] = L.marker([lat, lon], { 
            icon: userIcon,
            draggable: true,
            title: 'Twoja lokalizacja',
            alt: 'Twoja lokalizacja',
            zIndexOffset: 1000
        }).addTo(map);
        const userEl = this.userMarkers[mapId].getElement();
        if (userEl) {
            userEl.setAttribute('aria-label', 'Twoja lokalizacja');
        }

        this.userMarkers[mapId].bindPopup('<strong>Twoja lokalizacja</strong><br><small>Przeciągnij pinezkę lub kliknij na mapie</small>');

        // Handle drag
        this.userMarkers[mapId].on('dragend', (e) => {
            const pos = e.target.getLatLng();
            // Save to localStorage
            localStorage.setItem('userLocation', JSON.stringify({ lat: pos.lat, lon: pos.lng, timestamp: Date.now() }));
            if (this.dotNetRefs[mapId]) {
                this.dotNetRefs[mapId].invokeMethodAsync('OnUserLocationChanged', pos.lat, pos.lng);
            }
        });

        // Save to localStorage for use on other pages
        localStorage.setItem('userLocation', JSON.stringify({ lat, lon, timestamp: Date.now() }));

        // Notify Blazor
        if (notifyBlazor && this.dotNetRefs[mapId]) {
            this.dotNetRefs[mapId].invokeMethodAsync('OnUserLocationChanged', lat, lon);
        }
    },

    // Try to get browser geolocation
    requestGeolocation: function (mapId) {
        if (!navigator.geolocation) {
            console.log('Geolocation not supported');
            return;
        }

        navigator.geolocation.getCurrentPosition(
            (position) => {
                const lat = position.coords.latitude;
                const lon = position.coords.longitude;
                this.setUserLocation(mapId, lat, lon, true);
                
                // Center map on user
                const map = this.maps[mapId];
                if (map) {
                    map.setView([lat, lon], 10);
                }
            },
            (error) => {
                console.log('Geolocation error:', error.message);
                if (this.dotNetRefs[mapId]) {
                    this.dotNetRefs[mapId].invokeMethodAsync('OnGeolocationError', error.message);
                }
            },
            { enableHighAccuracy: true, timeout: 10000 }
        );
    },

    // Add rental shop markers
    addShopMarkers: function (mapId, locations) {
        console.log('Adding shop markers:', locations?.length || 0);
        
        const map = this.maps[mapId];
        const group = this.shopMarkerGroups[mapId];
        
        if (!map || !group) {
            console.log('Map or group not found');
            return;
        }

        // Clear existing shop markers
        group.clearLayers();

        if (!locations || locations.length === 0) {
            console.log('No locations to add');
            return;
        }

        locations.forEach((loc) => {
            if (loc.lat && loc.lon && loc.lat !== 0 && loc.lon !== 0) {
                // Shop icon - Coral #C83645 (matches Map.razor legend)
                const shopIcon = L.divIcon({
                    className: 'shop-marker',
                    html: `<div style="background: #C83645; color: #ffffff;
                                      width: 38px; height: 38px; border-radius: 50%; 
                                      display: flex; align-items: center; justify-content: center;
                                      border: 3px solid white; box-shadow: 0 3px 12px rgba(0,0,0,0.35);
                                      cursor: pointer;">
                                <svg xmlns="http://www.w3.org/2000/svg" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
                                    <path d="M3 9l9-7 9 7v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"></path>
                                    <polyline points="9 22 9 12 15 12 15 22"></polyline>
                                </svg>
                           </div>`,
                    iconSize: [38, 38],
                    iconAnchor: [19, 19],
                    popupAnchor: [0, -19]
                });

                const shopLabel = `Wypożyczalnia: ${loc.tenantName || 'punkt partnerski'}`;
                const marker = L.marker([loc.lat, loc.lon], {
                    icon: shopIcon,
                    title: shopLabel,
                    alt: shopLabel,
                    tenantId: String(loc.tenantId || '').toLowerCase()
                })
                    .bindPopup(this.createShopPopup(loc));

                marker.on('add', () => {
                    const el = marker.getElement();
                    if (el) {
                        el.setAttribute('aria-label', shopLabel);
                    }
                });

                group.addLayer(marker);
            }
        });

        console.log('Added', group.getLayers().length, 'markers');

        // Fit bounds to show all markers if we have them
        if (group.getLayers().length > 0) {
            const bounds = group.getBounds();
            if (bounds.isValid()) {
                map.fitBounds(bounds, { padding: [60, 60], maxZoom: 11 });
            }
        }
    },

    // Draw radius circle around user location
    setRadiusCircle: function (mapId, lat, lon, radiusKm) {
        const map = this.maps[mapId];
        if (!map) return;

        // Remove existing circle
        if (this.circles[mapId]) {
            map.removeLayer(this.circles[mapId]);
            delete this.circles[mapId];
        }

        if (radiusKm > 0 && lat && lon) {
            this.circles[mapId] = L.circle([lat, lon], {
                radius: radiusKm * 1000,
                color: '#1B2350',
                fillColor: '#2F3C7E',
                fillOpacity: 0.08,
                weight: 2,
                dashArray: '5, 5'
            }).addTo(map);

            // Fit to circle bounds
            map.fitBounds(this.circles[mapId].getBounds(), { padding: [30, 30] });
        }
    },

    // Clear radius circle
    clearRadiusCircle: function (mapId) {
        if (this.circles[mapId]) {
            this.maps[mapId]?.removeLayer(this.circles[mapId]);
            delete this.circles[mapId];
        }
    },

    // Center map
    centerMap: function (mapId, lat, lon, zoom) {
        const map = this.maps[mapId];
        if (map) {
            map.setView([lat, lon], zoom || map.getZoom());
        }
    },

    // Center the selected shop and expose its details immediately. The list action
    // previously moved the map only, leaving users without confirmation which marker
    // had been selected.
    focusShopMarker: function (mapId, tenantId, lat, lon, zoom) {
        const map = this.maps[mapId];
        if (!map) return;

        map.setView([lat, lon], zoom || map.getZoom());
        const wantedTenantId = String(tenantId || '').toLowerCase();
        const group = this.shopMarkerGroups[mapId];
        const marker = group?.getLayers().find(layer =>
            String(layer.options?.tenantId || '').toLowerCase() === wantedTenantId);

        if (marker) {
            window.setTimeout(() => marker.openPopup(), 0);
        }
    },

    // Navigate to products page with tenant filter
    goToProducts: function (tenantId) {
        const url = new URL('products', document.baseURI);
        if (tenantId) {
            url.searchParams.set('tenantId', tenantId);
        }
        window.location.assign(url.toString());
    },

    // Get user location from localStorage
    getUserLocation: function () {
        try {
            const stored = localStorage.getItem('userLocation');
            if (stored) {
                const data = JSON.parse(stored);
                // Check if location is not too old (7 days)
                if (data.timestamp && (Date.now() - data.timestamp) < 7 * 24 * 60 * 60 * 1000) {
                    return { lat: data.lat, lon: data.lon };
                }
            }
        } catch (e) {
            console.log('Error reading user location:', e);
        }
        return null;
    },

    // Clear user location from localStorage
    clearUserLocation: function () {
        localStorage.removeItem('userLocation');
    },

    // Calculate distance between two points (Haversine formula)
    calculateDistance: function (lat1, lon1, lat2, lon2) {
        const R = 6371; // Earth's radius in km
        const dLat = (lat2 - lat1) * Math.PI / 180;
        const dLon = (lon2 - lon1) * Math.PI / 180;
        const a = Math.sin(dLat / 2) * Math.sin(dLat / 2) +
                  Math.cos(lat1 * Math.PI / 180) * Math.cos(lat2 * Math.PI / 180) *
                  Math.sin(dLon / 2) * Math.sin(dLon / 2);
        const c = 2 * Math.atan2(Math.sqrt(a), Math.sqrt(1 - a));
        return R * c;
    },

    // Destroy map
    destroyMap: function (mapId) {
        if (this.circles[mapId]) {
            this.maps[mapId]?.removeLayer(this.circles[mapId]);
            delete this.circles[mapId];
        }
        if (this.shopMarkerGroups[mapId]) {
            this.shopMarkerGroups[mapId].clearLayers();
            delete this.shopMarkerGroups[mapId];
        }
        if (this.userMarkers[mapId]) {
            this.maps[mapId]?.removeLayer(this.userMarkers[mapId]);
            delete this.userMarkers[mapId];
        }
        if (this.maps[mapId]) {
            this.maps[mapId].remove();
            delete this.maps[mapId];
        }
        delete this.dotNetRefs[mapId];
    }
};
