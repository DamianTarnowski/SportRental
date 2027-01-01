(function () {
    // Responsive variant fallback for product/gallery images across SSR, InteractiveServer and WASM.
    window.srImg = function (img) {
        var fallback = img.dataset.fallbackSrc;
        var fallbackAlreadyTried = img.dataset.fallbackAttempted === "true";

        if (!fallbackAlreadyTried && fallback) {
            img.dataset.fallbackAttempted = 'true';
            img.removeAttribute('srcset');
            img.removeAttribute('sizes');

            var currentUrl = img.currentSrc || img.src;
            var fallbackUrl = fallback;
            try {
                currentUrl = new URL(currentUrl, document.baseURI).href;
                fallbackUrl = new URL(fallback, document.baseURI).href;
            } catch (_) {
            }
            if (currentUrl !== fallbackUrl) {
                img.src = fallback;
                return;
            }
        }

        img.onerror = null;
        img.removeAttribute('srcset');
        img.removeAttribute('sizes');
        img.src = "data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 400 300'%3E%3Crect width='400' height='300' fill='%23EBEEF5'/%3E%3Cg fill='none' stroke='%239AA4B8' stroke-width='7' stroke-linecap='round' stroke-linejoin='round'%3E%3Crect x='148' y='112' width='104' height='80' rx='8'/%3E%3Ccircle cx='176' cy='140' r='9'/%3E%3Cpath d='M156 188l34-32 22 22 18-18 22 22'/%3E%3C/g%3E%3C/svg%3E";
        img.style.objectFit = "cover";
    };

    // Browser-origin fetch bridge for InteractiveAuto Server phase:
    // preserves HttpOnly cookies (__Host-sr_access_token) and real client IP rate limiting.
    window.srBrowserFetch = async function (req) {
        var headers = {};
        if (req.headers) {
            for (var k in req.headers) {
                if (Object.prototype.hasOwnProperty.call(req.headers, k)) {
                    headers[k] = req.headers[k];
                }
            }
        }

        var init = {
            method: req.method || "GET",
            headers: headers,
            credentials: "include"
        };

        if (req.body !== null && req.body !== undefined && init.method !== "GET" && init.method !== "HEAD") {
            init.body = req.body;
        }

        var resp = await fetch(req.url, init);
        var text = await resp.text();
        var contentType = resp.headers.get("content-type") || "application/json";
        var location = resp.headers.get("location") || null;

        return {
            status: resp.status,
            statusText: resp.statusText || "",
            contentType: contentType,
            location: location,
            body: text
        };
    };

    // Kursor w pierwszym błędnym polu formularza, po narysowaniu komunikatów.
    window.srFocusFirstProblem = function (form) {
        requestAnimationFrame(function () {
            var root = document.querySelector(form);
            var field = root && (root.querySelector('input.invalid, [aria-invalid="true"]') ||
                Array.from(root.querySelectorAll('.delivery-address input')).find(function (input) { return !input.value.trim(); }));
            if (field) {
                field.focus({ preventScroll: true });
                field.scrollIntoView({ block: 'center' });
            }
        });
    };
})();
