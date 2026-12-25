// File downloads shared by the client and the partner panel.
window.downloadFile = function(fileName, contentType, base64Data) {
    const byteCharacters = atob(base64Data);
    const byteNumbers = new Array(byteCharacters.length);

    for (let i = 0; i < byteCharacters.length; i++) {
        byteNumbers[i] = byteCharacters.charCodeAt(i);
    }

    const blob = new Blob([new Uint8Array(byteNumbers)], { type: contentType });
    const url = URL.createObjectURL(blob);

    try {
        const link = document.createElement('a');
        link.download = fileName;
        link.href = url;
        document.body.appendChild(link);
        link.click();
        document.body.removeChild(link);
    } finally {
        URL.revokeObjectURL(url);
    }
};

window.downloadFileFromStream = async function(fileName, contentType, contentStreamReference) {
    const arrayBuffer = await contentStreamReference.arrayBuffer();
    const blob = new Blob([arrayBuffer], { type: contentType });
    const url = URL.createObjectURL(blob);

    try {
        const link = document.createElement('a');
        link.download = fileName;
        link.href = url;
        document.body.appendChild(link);
        link.click();
        document.body.removeChild(link);
    } finally {
        URL.revokeObjectURL(url);
    }
};

// The historical component name is shared with older clients. The visible
// scanner reads linear equipment barcodes. Only an explicit start opens video.
window.QrScanner = (() => {
    let desired = null;
    let active = null;
    let tail = Promise.resolve();
    const closed = () => ({ success: false, error: 'Widok skanera został zamknięty.' });

    // A previous component can be disposing while a new one is already rendered.
    // In particular, wait for a pending start to finish before stopping its tracks.
    function serialize(work) {
        const result = tail.then(work);
        tail = result.then(() => undefined, () => undefined);
        return result;
    }

    function mounted(entry) {
        return entry && entry === desired && entry.container.isConnected;
    }

    function owns(entry, id) {
        return entry && (!id || id === entry.id);
    }

    async function stopCamera(entry) {
        if (!entry?.scanner) return true;
        entry.reading = false;
        const tracks = [...entry.container.querySelectorAll('video')]
            .flatMap(video => video.srcObject?.getTracks() ?? []);
        try {
            const state = entry.scanner.getState();
            if (state === Html5QrcodeScannerState.SCANNING || state === Html5QrcodeScannerState.PAUSED)
                await entry.scanner.stop();
            return true;
        } catch {
            // The component may already have left the DOM.
            return false;
        } finally {
            for (const track of tracks) {
                if (track.readyState !== 'ended') track.stop();
            }
        }
    }

    async function clearActive() {
        const entry = active;
        if (!entry) return;
        active = null;
        await stopCamera(entry);
        try { entry.scanner.clear(); }
        catch { /* The element may already be detached. */ }
    }

    function init(id, callback) {
        const container = document.getElementById(id);
        if (!container) return Promise.resolve(closed());
        const entry = { id, container, callback, scanner: null, reading: false };
        desired = entry;
        return serialize(async () => {
            await clearActive();
            if (!mounted(entry)) return closed();
            try {
                await window.srAssets.scanner();
                if (!mounted(entry)) return closed();
                entry.scanner = new Html5Qrcode(id, {
                    verbose: false,
                    formatsToSupport: [
                        Html5QrcodeSupportedFormats.CODE_128,
                        Html5QrcodeSupportedFormats.CODE_39,
                        Html5QrcodeSupportedFormats.EAN_13,
                        Html5QrcodeSupportedFormats.EAN_8
                    ]
                });
                active = entry;
                return { success: true };
            } catch {
                return { success: false, error: 'Nie udało się przygotować skanera kodów.' };
            }
        });
    }

    function prepareVideo(container) {
        // Set playsinline before playback so the iOS player stays in the scanner.
        const apply = () => {
            for (const video of container.querySelectorAll('video')) {
                video.setAttribute('playsinline', 'true');
                video.muted = true;
                video.style.objectFit = 'cover';
            }
        };
        const observer = new MutationObserver(apply);
        observer.observe(container, { childList: true, subtree: true });
        apply();
        return observer;
    }

    function start(preferBack = true, id) {
        return serialize(async () => {
            const entry = active;
            if (!owns(entry, id) || !mounted(entry)) return closed();
            if (entry.reading) return { success: true };
            const observer = prepareVideo(entry.container);
            const facingMode = preferBack ? 'environment' : 'user';
            const configuration = {
                fps: 15,
                disableFlip: false,
                experimentalFeatures: { useBarCodeDetectorIfSupported: true },
                videoConstraints: { facingMode, width: { ideal: 1920 }, height: { ideal: 1080 } }
            };
            const ios = /iPad|iPhone|iPod/.test(navigator.userAgent) ||
                (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
            if (!ios) configuration.aspectRatio = 4 / 3;

            const accept = text => {
                if (!mounted(entry) || !entry.reading || active !== entry) return;
                // The same code can be visible in several consecutive frames.
                entry.reading = false;
                entry.callback.invokeMethodAsync('OnQrCodeScanned', text)
                    .catch(() => stop(entry.id));
            };

            try {
                try {
                    await entry.scanner.start({ facingMode }, configuration, accept, () => {});
                } catch (error) {
                    if (error?.name === 'NotAllowedError' || String(error).includes('NotAllowedError') || !mounted(entry))
                        throw error;
                    const cameras = await Html5Qrcode.getCameras();
                    if (!mounted(entry)) return closed();
                    const fallback = cameras?.find(c => /back|environment/i.test(c.label)) ?? cameras?.at(-1);
                    if (!fallback) throw error;
                    // Camera id and videoConstraints compete in html5-qrcode.
                    const options = { ...configuration };
                    delete options.videoConstraints;
                    await entry.scanner.start(fallback.id, options, accept, () => {});
                }
                // html5-qrcode resolves start from the first 'playing' event,
                // before the browser settles play(). Finish that transition
                // before a queued close can remove the video element.
                const video = entry.container.querySelector('video');
                if (video && !video.paused)
                    await video.play();
                if (!mounted(entry)) {
                    await clearActive();
                    return closed();
                }
                entry.reading = true;
                return { success: true };
            } catch (error) {
                await stopCamera(entry);
                const denied = error?.name === 'NotAllowedError' || String(error).includes('NotAllowedError');
                return { success: false, error: denied
                    ? 'Brak dostępu do kamery. Sprawdź uprawnienia w przeglądarce.'
                    : 'Nie udało się uruchomić kamery. Sprawdź, czy jest dostępna.' };
            } finally {
                observer.disconnect();
            }
        });
    }

    function stop(id) {
        return serialize(async () => ({ success: !owns(active, id) || await stopCamera(active) }));
    }

    function toggleFlash(id) {
        return serialize(async () => {
            const entry = active;
            try {
                if (owns(entry, id) && mounted(entry) && entry.scanner.getRunningTrackCapabilities()?.torch) {
                    const flashOn = !entry.scanner.getRunningTrackSettings().torch;
                    await entry.scanner.applyVideoConstraints({ advanced: [{ torch: flashOn }] });
                    return { success: true, flashOn };
                }
            } catch { /* Some cameras do not support torch control. */ }
            return { success: false, flashOn: false };
        });
    }

    function dispose(id) {
        if (owns(desired, id)) desired = null;
        return serialize(async () => {
            if (owns(active, id)) await clearActive();
        });
    }

    return { init, start, stop, toggleFlash, dispose };
})();
