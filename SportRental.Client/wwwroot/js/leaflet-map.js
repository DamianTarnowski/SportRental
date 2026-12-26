// The catalog reads a saved position without loading Leaflet or the shop renderer.
window.leafletMap = {
    maps: Object.create(null),
    owners: Object.create(null),
    loads: Object.create(null),
    views: Object.create(null),
    shopMarkerGroups: Object.create(null),

    valid(lat, lon) {
        return Number.isFinite(lat) && Number.isFinite(lon) &&
            Math.abs(lat) <= 90 && Math.abs(lon) <= 180 && (lat !== 0 || lon !== 0);
    },

    getUserLocation() {
        try {
            const saved = JSON.parse(localStorage.getItem('userLocation'));
            if (!saved || !this.valid(saved.lat, saved.lon) || !Number.isFinite(saved.timestamp)) return null;
            const elapsed = Date.now() - saved.timestamp;
            if (elapsed >= 0 && elapsed < 7 * 86400000) return { lat: saved.lat, lon: saved.lon };
        } catch { /* The catalog still works when storage is disabled. */ }
        return null;
    },

    async initMap(id, lat, lon, zoom, reference, owner) {
        const container = document.getElementById(id);
        if (!container) return false;
        this.destroyMap(id);
        this.owners[id] = owner;
        const load = this.loads[id] = Symbol();
        try {
            await Promise.all([window.srAssets.leaflet(), window.srAssets.pickupMap()]);
            if (this.loads[id] !== load) return false;
            if (!container.isConnected) {
                this.destroyMap(id, owner);
                return false;
            }
            this.mount(id, container, lat, lon, zoom, reference, owner);
            delete this.loads[id];
            return true;
        } catch (error) {
            if (this.loads[id] !== load) return false;
            this.destroyMap(id, owner);
            throw error;
        }
    },

    destroyMap(id, owner) {
        if (owner && this.owners[id] !== owner) return;
        delete this.loads[id];
        delete this.owners[id];
        const view = this.views[id];
        delete this.views[id];
        delete this.shopMarkerGroups[id];
        delete this.maps[id];
        if (!view) return;
        view.removal?.disconnect();
        view.resize?.disconnect();
        if (view.frame != null) cancelAnimationFrame(view.frame);
        view.cleanup?.();
        view.map.remove();
    }
};
