// The route that is leaving can be disposed after the next page has subscribed.
(() => {
    const mobile = window.matchMedia('(max-width: 767px)');
    let current;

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
