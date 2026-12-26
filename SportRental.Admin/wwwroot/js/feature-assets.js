// The host supplies fingerprinted local URLs for optional browser libraries.
// A pending request is shared across interactive roots and across repeated clicks.
(() => {
    const urls = document.currentScript.dataset;
    const cache = new Map();
    let overview;

    function resource(url, style = false) {
        const previous = cache.get(url);
        if (previous && (!style || previous.element.isConnected)) return previous.ready;

        const element = document.createElement(style ? 'link' : 'script');
        if (style) {
            element.rel = 'stylesheet';
            element.href = url;
        } else {
            element.src = url;
        }

        const ready = new Promise((resolve, reject) => {
            element.onload = resolve;
            element.onerror = () => {
                if (cache.get(url)?.element === element) cache.delete(url);
                element.remove();
                reject(new Error('Nie udało się wczytać biblioteki. Spróbuj ponownie.'));
            };
        });
        cache.set(url, { element, ready });
        document.head.appendChild(element);
        return ready;
    }

    window.srAssets = {
        restoreStyles() {
            // Enhanced navigation can reconcile the head independently of
            // a still-mounted map. Keep an in-flight link and its listeners.
            for (const { element } of cache.values())
                if (element.tagName === 'LINK' && !element.isConnected) document.head.appendChild(element);
        },
        leaflet: () => Promise.all([resource(urls.leaflet), resource(urls.leafletCss, true)]),
        pickupMap: () => resource(urls.pickupMap),
        pickupOverview: () => overview ??= Promise.all([
            resource(urls.pickupOverview),
            fetch(urls.pickupData).then(response => {
                if (!response.ok) throw new Error('Nie udało się wczytać podkładu.');
                return response.json();
            })
        ]).then(([, data]) => data).catch(error => {
            overview = null;
            throw error;
        }),
        cropper: () => Promise.all([resource(urls.croppie), resource(urls.croppieCss, true)]),
        scanner: () => resource(urls.barcode)
    };
})();
