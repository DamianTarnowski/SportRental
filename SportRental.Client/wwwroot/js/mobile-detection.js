// The route that is leaving can be disposed after the next page has subscribed.
(() => {
    const mobile = window.matchMedia('(max-width: 767px)');
    let current;

    // Enhanced navigation rewrites the address before loading the new HTML.
    // Replace a filter only on the page where the edit originated. A delayed
    // server response must not overwrite an intervening link or Back action.
    window.srReplaceCatalogQuery = (origin, target) => {
        const source = new URL(origin, document.baseURI);
        const destination = new URL(target, document.baseURI);
        const current = new URL(location.href);
        current.hash = '';
        if (source.href !== current.href || destination.origin !== current.origin ||
            destination.pathname.replace(/\/$/, '').toLowerCase() !== current.pathname.replace(/\/$/, '').toLowerCase())
            return false;
        if (typeof window.Blazor?.navigateTo !== 'function') return null;
        window.Blazor.navigateTo(destination.href, { forceLoad: false, replaceHistoryEntry: true });
        return true;
    };

    function notify() {
        const owner = current;
        if (!owner) return;
        return owner.ref.invokeMethodAsync('OnScreenResize', mobile.matches).catch(error => {
            if (owner === current) {
                window.removeMobileDetection(owner.id);
                console.warn('Nie udało się odświeżyć układu strony.', error);
            }
        });
    }

    window.setupMobileDetection = (ref, id) => {
        current = { ref, id };
        mobile.addEventListener('change', notify);
        return notify();
    };

    window.removeMobileDetection = id => {
        if (current?.id !== id) return;
        mobile.removeEventListener('change', notify);
        current = undefined;
    };
})();
