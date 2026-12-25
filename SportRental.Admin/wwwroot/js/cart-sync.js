// The cart can be opened in several tabs or interactive Blazor roots. A Web
// Lock spans the most recent read, the stock operation and the final write.
(() => {
    if (window.srCart) return;

    const observers = new Map();
    const waiting = new Map();
    const writers = new Map();

    function notify(key, source) {
        for (const [id, observer] of observers) {
            if (id === source || key !== null && observer.key !== key) continue;
            // Do not wait for another renderer while this one still owns a lock.
            observer.callback.invokeMethodAsync("CartStorageChanged").catch(() => {
                // A disconnected renderer will read the current value again on
                // its next change. Unsubscription is owned by the .NET scope.
            });
        }
    }

    function release(ticket) {
        waiting.get(ticket)?.controller.abort();
        const writer = writers.get(ticket);
        if (!writer) return;
        writers.delete(ticket);
        clearTimeout(writer.timer);
        writer.unlock();
    }

    function disconnect(id) {
        observers.delete(id);
        for (const [ticket, request] of waiting) {
            if (request.id === id) release(ticket);
        }
        for (const [ticket, writer] of writers) {
            if (writer.id === id) release(ticket);
        }
    }

    function connect(id, key, callback) {
        let raw;
        try {
            raw = localStorage.getItem(key);
        } catch {
            return null;
        }
        observers.set(id, { key, callback });
        return { raw };
    }

    function begin(id, ticket) {
        const observer = observers.get(id);
        if (!observer || waiting.has(ticket) || writers.has(ticket)) return null;

        return new Promise(resolve => {
            const controller = new AbortController();
            waiting.set(ticket, { id, controller });
            const timeout = setTimeout(() => controller.abort(), 15000);

            function failed() {
                waiting.delete(ticket);
                clearTimeout(timeout);
                resolve(null);
            }

            function acquired() {
                return new Promise(unlock => {
                    clearTimeout(timeout);
                    waiting.delete(ticket);
                    if (controller.signal.aborted || observers.get(id) !== observer) {
                        unlock();
                        resolve(null);
                        return;
                    }

                    const key = observer.key;
                    let raw;
                    try {
                        raw = localStorage.getItem(key);
                    } catch {
                        unlock();
                        resolve(null);
                        return;
                    }
                    // If a server circuit disappears, other tabs must eventually
                    // proceed. A late reply cannot commit with an expired ticket.
                    const timer = setTimeout(() => release(ticket), 120000);
                    writers.set(ticket, { id, key, raw, timer, unlock });
                    resolve({ raw });
                });
            }

            if (navigator.locks?.request) {
                navigator.locks.request(observer.key, { signal: controller.signal }, acquired).catch(failed);
            } else {
                // In older or non-secure browsers the check in commit still
                // detects an intervening storage notification before writing.
                acquired().catch(failed);
            }
        });
    }

    function commit(ticket, json) {
        const writer = writers.get(ticket);
        if (!writer || localStorage.getItem(writer.key) !== writer.raw) return false;
        localStorage.setItem(writer.key, json);
        writer.raw = json;
        notify(writer.key, writer.id);
        return true;
    }

    window.addEventListener("storage", event => {
        if (event.storageArea === localStorage) notify(event.key);
    });
    window.addEventListener("pageshow", event => {
        if (event.persisted) notify(null);
    });
    window.addEventListener("pagehide", () => {
        for (const request of waiting.values()) request.controller.abort();
        for (const ticket of writers.keys()) release(ticket);
    });

    window.srCart = { connect, begin, commit, release, disconnect };
})();
