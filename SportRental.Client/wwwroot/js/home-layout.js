window.rentSpotHomeLayout = (() => {
    let scrollHandler = null;
    let componentRef = null;

    function detachScroll() {
        if (scrollHandler) {
            window.removeEventListener('scroll', scrollHandler);
        }
        scrollHandler = null;
        componentRef = null;
    }

    function attachScroll(dotNetRef) {
        detachScroll();
        componentRef = dotNetRef;
        let lastScrolled;
        scrollHandler = () => {
            const scrolled = window.scrollY > 50;
            if (lastScrolled === scrolled) return;
            lastScrolled = scrolled;
            componentRef?.invokeMethodAsync('SetScrolled', scrolled);
        };
        window.addEventListener('scroll', scrollHandler, { passive: true });
        scrollHandler();
    }

    return { attachScroll, detachScroll };
})();
