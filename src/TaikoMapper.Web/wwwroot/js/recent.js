// The last few analyses, kept in this browser's IndexedDB so a reload or another visit can open one again without
// sending the song to the PC again: the song, the maps sent with it, the timing asked for and the report. Nothing here
// leaves the browser. Two stores, so the list is read without the songs and reports: 'meta' (a line each) and 'data'.
window.taikoRecent = (() => {
    'use strict';

    const keep = 5;

    const open = () => new Promise((resolve, reject) => {
        const request = indexedDB.open('taiko-recent', 1);
        request.onupgradeneeded = () => {
            request.result.createObjectStore('meta', { keyPath: 'id' });
            request.result.createObjectStore('data');
        };
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });

    // Runs `work` in one transaction over both stores; resolves with what it set in `out.value`.
    async function run(mode, work) {
        const db = await open();
        try {
            return await new Promise((resolve, reject) => {
                const transaction = db.transaction(['meta', 'data'], mode);
                const out = { value: undefined };
                work(transaction.objectStore('meta'), transaction.objectStore('data'), out);
                transaction.oncomplete = () => resolve(out.value);
                transaction.onerror = () => reject(transaction.error);
                transaction.onabort = () => reject(transaction.error ?? new Error('the browser refused to keep it'));
            });
        } finally {
            db.close();
        }
    }

    const list = () => run('readonly', (meta, data, out) => {
        const request = meta.getAll();
        request.onsuccess = () => { out.value = request.result.sort((a, b) => b.at - a.at); };
    });

    return {
        /** The analyses kept, latest first: { id, at, name, bpm, maps, durationMs } each. */
        list,

        /** One analysis kept: { song, request, raw, maps: [{ name, file }], mapsFrom }, or null. */
        get: (id) => run('readonly', (meta, data, out) => {
            const request = data.get(id);
            request.onsuccess = () => { out.value = request.result ?? null; };
        }),

        /**
         * Keeps an analysis (in place of an older one of the same song), and forgets the oldest past the last five.
         * Rejects when the browser won't keep that much (its storage is full or limited).
         */
        async put(line, entry) {
            const older = await list();
            await run('readwrite', (meta, data) => {
                meta.put(line);
                data.put(entry, line.id);
                for (const old of older.filter((o) => o.id !== line.id).slice(keep - 1)) {
                    meta.delete(old.id);
                    data.delete(old.id);
                }
            });
        },

        forget: (id) => run('readwrite', (meta, data) => {
            meta.delete(id);
            data.delete(id);
        }),
    };
})();
