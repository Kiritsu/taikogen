// Opens a beatmap set (.osz, a zip archive) in the browser, to take out its song and its .osu files: only the archive
// is read here, never the beatmaps themselves (those go to the person's PC, where osu!'s own code reads them).
// Reads just the archive's directory and the files asked for, so a set with a video stays quick.
(() => {
    'use strict';

    const u16 = (view, at) => view.getUint16(at, true);
    const u32 = (view, at) => view.getUint32(at, true);

    // The files in the archive: { name, size, read() → Promise<Uint8Array> } each.
    async function entries(file) {
        // The end-of-directory record is in the last 22 bytes, or up to 64 KB earlier behind a comment.
        const tailSize = Math.min(file.size, 22 + 65535);
        const tail = new DataView(await file.slice(file.size - tailSize).arrayBuffer());
        let end = -1;
        for (let i = tailSize - 22; i >= 0; i--) {
            if (u32(tail, i) === 0x06054b50) {
                end = i;
                break;
            }
        }
        if (end < 0)
            throw new Error('it isn\'t a zip archive');
        const count = u16(tail, end + 10);
        const size = u32(tail, end + 12);
        const offset = u32(tail, end + 16);
        if (count === 0xffff || offset === 0xffffffff)
            throw new Error('it is too large an archive');

        const directory = new DataView(await file.slice(offset, offset + size).arrayBuffer());
        const names = new TextDecoder();
        const list = [];
        for (let at = 0, i = 0; i < count; i++) {
            if (at + 46 > directory.byteLength || u32(directory, at) !== 0x02014b50)
                throw new Error('the archive is damaged');
            const method = u16(directory, at + 10);
            const compressed = u32(directory, at + 20);
            const uncompressed = u32(directory, at + 24);
            const nameLength = u16(directory, at + 28);
            const extraLength = u16(directory, at + 30);
            const commentLength = u16(directory, at + 32);
            const local = u32(directory, at + 42);
            const name = names.decode(new Uint8Array(directory.buffer, directory.byteOffset + at + 46, nameLength));
            list.push({ name, size: uncompressed, read: () => read(file, method, compressed, local) });
            at += 46 + nameLength + extraLength + commentLength;
        }
        return list;
    }

    async function read(file, method, compressed, local) {
        const header = new DataView(await file.slice(local, local + 30).arrayBuffer());
        if (u32(header, 0) !== 0x04034b50)
            throw new Error('the archive is damaged');
        const start = local + 30 + u16(header, 26) + u16(header, 28);
        const data = file.slice(start, start + compressed);
        if (method === 0)
            return new Uint8Array(await data.arrayBuffer());
        if (method !== 8)
            throw new Error('the archive is packed in a way this page can\'t read');
        if (typeof DecompressionStream === 'undefined')
            throw new Error('this browser can\'t unpack archives: choose the song and its .osu files instead');
        return new Uint8Array(await new Response(data.stream().pipeThrough(new DecompressionStream('deflate-raw'))).arrayBuffer());
    }

    window.taikoOsz = { entries };
})();
