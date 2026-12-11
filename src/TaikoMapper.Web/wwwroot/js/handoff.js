// Hands a song from the analysis page to the generator page: the file waits in this browser's IndexedDB for the moment
// it takes to change pages (a File can't travel in a link), and is never sent anywhere. The timing travels in the link.
window.taikoHandoff = (() => {
    'use strict';

    const open = () => new Promise((resolve, reject) => {
        const request = indexedDB.open('taiko', 1);
        request.onupgradeneeded = () => request.result.createObjectStore('handoff');
        request.onsuccess = () => resolve(request.result);
        request.onerror = () => reject(request.error);
    });

    async function run(work) {
        const db = await open();
        try {
            await new Promise((resolve, reject) => {
                const transaction = db.transaction('handoff', 'readwrite');
                work(transaction.objectStore('handoff'));
                transaction.oncomplete = () => resolve();
                transaction.onerror = () => reject(transaction.error);
                transaction.onabort = () => reject(transaction.error);
            });
        } finally {
            db.close();
        }
    }

    return {
        /** Keeps the song (a File) for the generator page. */
        put: (file) => run((store) => store.put({ file, at: Date.now() }, 'song')),

        /** The song handed over in the last few minutes, or null; taken out either way. */
        async take(maxAgeMs = 10 * 60 * 1000) {
            let kept = null;
            await run((store) => {
                const request = store.get('song');
                request.onsuccess = () => {
                    kept = request.result ?? null;
                    store.delete('song');
                };
            });
            return kept && Date.now() - kept.at <= maxAgeMs ? kept.file : null;
        },
    };
})();
