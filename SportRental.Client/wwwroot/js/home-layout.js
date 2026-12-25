window.rentSpotHomeLayout = (() => {
    let current;

    function detachScroll(id) {
        if (current?.id !== id) return;
        window.removeEventListener('scroll', current.handler);
        current = undefined;
    }

    function attachScroll(id, component) {
        if (current) detachScroll(current.id);
        let lastScrolled;
        const handler = () => {
            const scrolled = window.scrollY > 50;
            if (lastScrolled === scrolled) return;
            lastScrolled = scrolled;
            component.invokeMethodAsync('SetScrolled', scrolled).catch(() => detachScroll(id));
        };
        current = { id, handler };
        window.addEventListener('scroll', handler, { passive: true });
        handler();
    }

    return { attachScroll, detachScroll };
})();
