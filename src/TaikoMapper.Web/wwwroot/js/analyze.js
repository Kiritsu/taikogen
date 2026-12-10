// The analysis page: sends a song to the person's PC to analyse (the timing, onset detection and grid snapping that
// generation starts from), then draws the report on a timeline that zooms from the whole song down to single hits,
// with the song playing from this browser. The PC does the work; the site only passes messages and files along.
(() => {
    'use strict';

    const $ = (id) => document.getElementById(id);
    const player = $('player');

    // ---- API ---------------------------------------------------------------------------------------------------

    async function api(path, options = {}) {
        const response = await fetch(path, { ...options, headers: { 'X-Taiko': '1', ...(options.headers || {}) } });
        if (response.status === 401) {
            location.href = '/login';
            throw new Error('Signed out.');
        }
        const isJson = (response.headers.get('content-type') || '').includes('json');
        const body = isJson ? await response.json() : null;
        if (!response.ok)
            throw new Error(body?.detail || body?.title || `The site answered ${response.status}.`);
        return body;
    }

    function upload(path, form) {
        return new Promise((resolve, reject) => {
            const request = new XMLHttpRequest();
            const bar = $('upload-progress');
            request.open('POST', path);
            request.setRequestHeader('X-Taiko', '1');
            request.responseType = 'json';
            request.upload.onprogress = (event) => { if (event.lengthComputable) bar.value = event.loaded / event.total; };
            request.onload = () => {
                bar.hidden = true;
                if (request.status === 401) location.href = '/login';
                if (request.status >= 200 && request.status < 300) resolve(request.response);
                else reject(new Error(request.response?.detail || `The site answered ${request.status}.`));
            };
            request.onerror = () => { bar.hidden = true; reject(new Error('The upload failed: check your connection.')); };
            bar.value = 0;
            bar.hidden = false;
            request.send(form);
        });
    }

    const showError = (message) => { $('error').textContent = message || ''; };

    function setStage(text, kind = '') {
        $('stage').textContent = text;
        $('stage').className = `status ${kind}`;
    }

    // ---- your PC -------------------------------------------------------------------------------------------------

    let agent = { online: false, agent: null };
    const canAnalyse = () => agent.online && (agent.agent?.features || []).includes('analysis');

    function renderAgent(status) {
        agent = status;
        const line = $('pc-status');
        line.replaceChildren();
        if (status.online && canAnalyse()) {
            line.textContent = `Your PC is connected: ${status.agent.name}.`;
            line.className = 'status ok';
        } else if (status.online) {
            line.append(`Your PC (${status.agent.name}) runs an older agent that can't analyse songs: download it again from the `,
                link('/', 'Generate page'), ' and restart it.');
            line.className = 'status warn';
        } else {
            line.append('Your PC isn\'t connected: start the agent on it (set it up on the ', link('/', 'Generate page'), ').');
            line.className = 'status warn';
        }
        updateAnalyse();
    }

    function link(href, text) {
        const a = document.createElement('a');
        a.href = href;
        a.textContent = text;
        return a;
    }

    // ---- the song and its analysis -------------------------------------------------------------------------------

    let song = null;
    let songUrl = null;
    let busy = false;
    let pending = null; // the analysis waited for: { id }
    let early = [];     // hub messages that came before the upload's answer said which analysis is ours

    function chooseSong(file) {
        if (!file)
            return;
        showError('');
        if (!/\.(mp3|ogg|wav)$/i.test(file.name))
            return showError('The song must be an .mp3, .ogg or .wav file.');
        song = file;
        if (songUrl)
            URL.revokeObjectURL(songUrl);
        songUrl = URL.createObjectURL(file);
        pause();
        player.src = songUrl;
        $('drop-label').textContent = `${file.name} · ${(file.size / 1024 / 1024).toFixed(1)} MB`;
        $('drop').classList.add('chosen');
        $('bpm').value = '';
        $('offset').value = '';
        $('viewer').hidden = true;
        report = null;
        if (canAnalyse())
            analyse();
        updateAnalyse();
    }

    $('audio').addEventListener('change', (event) => chooseSong(event.target.files[0]));
    const drop = $('drop');
    drop.addEventListener('dragover', (event) => { event.preventDefault(); drop.classList.add('over'); });
    drop.addEventListener('dragleave', () => drop.classList.remove('over'));
    drop.addEventListener('drop', (event) => {
        event.preventDefault();
        drop.classList.remove('over');
        chooseSong(event.dataTransfer.files[0]);
    });

    function updateAnalyse() {
        $('analyse').disabled = !song || busy || !canAnalyse();
        $('analyse').textContent = report ? 'Analyse again' : 'Analyse';
    }

    $('analyse').addEventListener('click', () => analyse());

    async function analyse() {
        showError('');
        const request = {};
        const bpmText = $('bpm').value.trim();
        const offsetText = $('offset').value.trim();
        if (bpmText) {
            const bpm = Number(bpmText);
            if (!(bpm >= 20 && bpm <= 1000))
                return showError('The BPM must be between 20 and 1000.');
            request.bpm = bpm;
        }
        if (offsetText) {
            const offset = Number(offsetText);
            if (!Number.isFinite(offset) || Math.abs(offset) > 3600000)
                return showError('The offset must be a number of milliseconds within the song.');
            request.offsetMs = offset;
        }

        const form = new FormData();
        form.append('audio', song, song.name);
        form.append('request', JSON.stringify(request));
        busy = true;
        pending = null;
        early = [];
        updateAnalyse();
        setStage('Sending the song to your PC…');
        try {
            const started = await upload('/api/analyses', form);
            pending = { id: started.jobId };
            setStage('Waiting for your PC…');
            // A fast PC may have answered before the upload did.
            const missed = early.filter((m) => m.id === pending.id);
            early = [];
            for (const message of missed)
                message.handle();
        } catch (error) {
            busy = false;
            setStage('');
            showError(error.message);
            updateAnalyse();
        }
    }

    const stageText = {
        Queued: 'Waiting for your PC…',
        Downloading: 'Your PC is downloading the song…',
        Analyzing: 'Your PC is analysing the song…',
        Uploading: 'Your PC is sending the analysis…',
    };

    function route(id, handle) {
        if (pending && id === pending.id)
            handle();
        else if (busy && !pending)
            early.push({ id, handle });
    }

    async function finished(seconds) {
        const id = pending.id;
        try {
            const result = await api(`/api/analyses/${id}/result`);
            if (!pending || pending.id !== id)
                return;
            load(result);
            setStage(seconds === undefined ? 'Analysed on your PC.' : `Analysed in ${seconds.toFixed(1)} s on your PC.`, 'ok');
        } catch (error) {
            showError(error.message);
            setStage('');
        }
        busy = false;
        pending = null;
        updateAnalyse();
    }

    function failed(message) {
        busy = false;
        pending = null;
        setStage('');
        showError(message);
        updateAnalyse();
    }

    // After a reconnection that may have missed the end of the analysis.
    async function catchUp() {
        if (!pending)
            return;
        try {
            const view = await api(`/api/analyses/${pending.id}`);
            if (view.stage === 'Done')
                await finished();
            else if (view.stage === 'Failed')
                failed(view.error || 'The analysis failed.');
            else if (stageText[view.stage])
                setStage(stageText[view.stage]);
        } catch {
            // the next reconnection tries again
        }
    }

    // ---- the report ----------------------------------------------------------------------------------------------

    let report = null; // the report, prepared for drawing (see load)

    function bytes(base64) {
        const text = atob(base64);
        const values = new Uint8Array(text.length);
        for (let i = 0; i < text.length; i++)
            values[i] = text.charCodeAt(i);
        return values;
    }

    function load(raw) {
        const segments = raw.timing.segments.map((s) => ({ start: s.startMs, bpm: s.bpm, meter: s.beatsPerMeasure, beat: 60000 / s.bpm, barBase: 0 }));
        for (let i = 1; i < segments.length; i++) {
            const previous = segments[i - 1];
            const bars = (segments[i].start - previous.start) / previous.beat / previous.meter;
            segments[i].barBase = previous.barBase + Math.ceil(bars - 1e-6);
        }
        const onsets = raw.onsets.map((o) => ({
            time: o.timeMs, snapped: o.snappedMs, divisor: o.divisor, residual: o.residualMs, onTick: o.onTick, strength: o.strength,
            x: o.onTick ? o.snappedMs : o.timeMs, // where it is drawn
        }));
        onsets.sort((a, b) => a.x - b.x);
        report = {
            raw,
            duration: Math.max(raw.durationMs, 1000),
            segments,
            strength: { rate: raw.strength.frameRate, first: raw.strength.firstMs, values: bytes(raw.strength.values) },
            spectrum: { rate: raw.spectrum.frameRate, first: raw.spectrum.firstMs, bands: raw.spectrum.bands, values: bytes(raw.spectrum.values) },
            onsets,
            ticks: onsets.filter((o) => o.onTick).map((o) => ({ time: o.snapped, strength: o.strength })).sort((a, b) => a.time - b.time),
        };
        view.start = 0;
        view.span = report.duration;
        $('viewer').hidden = false;
        renderFacts();
        resize();
        updateAnalyse();
    }

    // ---- timing helpers ------------------------------------------------------------------------------------------

    const divisorName = { 1: '1/1', 2: '1/2', 3: '1/3', 4: '1/4', 6: '1/6', 8: '1/8', 12: '1/12', 16: '1/16' };

    function segmentIndexAt(ms) {
        const segments = report.segments;
        let index = 0;
        for (let i = 1; i < segments.length && segments[i].start <= ms; i++)
            index = i;
        return index;
    }

    function clockText(ms) {
        const sign = ms < 0 ? '-' : '';
        ms = Math.abs(ms);
        const minutes = Math.floor(ms / 60000);
        const seconds = (ms - minutes * 60000) / 1000;
        return `${sign}${minutes}:${seconds.toFixed(3).padStart(6, '0')}`;
    }

    function gcd(a, b) { return b ? gcd(b, a % b) : a; }

    // "bar 12, beat 3 + 1/4" (the fraction when the time is on a 1/48 tick of the beat).
    function positionText(ms) {
        const segment = report.segments[segmentIndexAt(ms)];
        const beats = (ms - segment.start) / segment.beat;
        const bar = Math.floor(beats / segment.meter);
        const inBar = beats - bar * segment.meter;
        const beat = Math.floor(inBar);
        const tick = Math.round((inBar - beat) * 48);
        if (ms < report.segments[0].start - 1)
            return 'before the first beat';
        let text = `bar ${segment.barBase + bar + 1}, beat ${beat + 1}`;
        const g = gcd(tick, 48);
        if (tick > 0 && tick < 48 && 48 / g <= 16 && Math.abs((inBar - beat) * 48 - tick) * segment.beat / 48 < 2)
            text += ` + ${tick / g}/${48 / g}`;
        return text;
    }

    // ---- facts ---------------------------------------------------------------------------------------------------

    function fact(title, value, note) {
        const box = document.createElement('div');
        box.className = 'fact';
        const h = document.createElement('h3');
        h.textContent = title;
        box.append(h);
        if (value !== null) {
            const v = document.createElement('div');
            v.className = 'value';
            v.textContent = value;
            box.append(v);
        }
        if (note) {
            const n = document.createElement('div');
            n.className = 'note';
            n.textContent = note;
            box.append(n);
        }
        return box;
    }

    function renderFacts() {
        const raw = report.raw;
        const timing = raw.timing;
        const facts = $('facts');
        facts.replaceChildren();

        const tempoText = report.segments.map((s) => `${+s.bpm.toFixed(2)}`).join(' → ');
        facts.append(fact('Tempo', `${tempoText} BPM`,
            report.segments.length > 1 ? `${report.segments.length} timing sections` : (timing.bpmOverridden ? 'set by hand' : `detected, ${Math.round(timing.confidence * 100)}% sure`)));

        facts.append(fact('First beat (offset)', `${Math.round(report.segments[0].start)} ms`,
            timing.offsetOverridden ? 'set by hand' : 'detected'));

        // Tempo detection's usual mistakes are half and double the tempo: offer those with what it weighed.
        const detected = report.segments[0].bpm;
        const tempos = [
            ...timing.candidates.slice(1, 6).map((c) => ({ bpm: c.bpm, label: `${+c.bpm.toFixed(2)} (${Math.round(c.strength * 100)}%)` })),
            { bpm: detected / 2, label: `half: ${+(detected / 2).toFixed(2)}` },
            { bpm: detected * 2, label: `double: ${+(detected * 2).toFixed(2)}` },
        ].filter((t) => t.bpm >= 20 && t.bpm <= 1000);
        const box = fact('Try another tempo', null, 'Fills in the BPM to analyse again with.');
        for (const tempo of tempos) {
            const chip = document.createElement('button');
            chip.type = 'button';
            chip.className = 'chip';
            chip.textContent = tempo.label;
            chip.addEventListener('click', () => {
                $('bpm').value = +tempo.bpm.toFixed(2);
                $('timing').open = true;
                $('song-card').scrollIntoView({ behavior: 'smooth' });
            });
            box.append(chip);
        }
        facts.append(box);

        const onsets = report.onsets;
        const onTick = onsets.filter((o) => o.onTick);
        const meanResidual = onTick.length ? onTick.reduce((sum, o) => sum + Math.abs(o.residual), 0) / onTick.length : 0;
        facts.append(fact('Onsets', `${onsets.length}`,
            `${onsets.length ? Math.round(onTick.length / onsets.length * 100) : 0}% on the grid, ${meanResidual.toFixed(1)} ms from their tick on average`));

        const snaps = fact('Where they snapped', null, null);
        const table = document.createElement('div');
        table.className = 'snaps';
        const counts = [1, 2, 4, 8, 16, 3, 6, 12].map((d) => ({ label: divisorName[d], color: `var(--snap-${d})`, count: onTick.filter((o) => o.divisor === d).length }));
        counts.push({ label: 'off', color: 'var(--off)', count: onsets.length - onTick.length });
        const most = Math.max(1, ...counts.map((c) => c.count));
        for (const c of counts) {
            const label = document.createElement('span');
            label.textContent = c.label;
            const bar = document.createElement('span');
            bar.className = 'bar';
            bar.style.background = c.color;
            bar.style.width = `${(c.count / most) * 100}%`;
            const count = document.createElement('span');
            count.className = 'count';
            count.textContent = c.count;
            table.append(label, bar, count);
        }
        snaps.append(table);
        facts.append(snaps);

        facts.append(fact('Length', clockText(raw.durationMs).replace(/\.\d+$/, ''), null));
    }

    // ---- drawing -------------------------------------------------------------------------------------------------

    const view = { start: 0, span: 10000 };
    const overview = $('overview');
    const timeline = $('timeline');
    let colors = {};
    let overviewImage = null; // the whole song's heat strip, redrawn on resize
    let hover = null;         // the time under the pointer, or null
    let drawQueued = false;

    function readColors() {
        const style = getComputedStyle(document.documentElement);
        const get = (name) => style.getPropertyValue(name).trim();
        colors = {
            text: get('--text'), muted: get('--muted'), border: get('--border'), card: get('--card'), input: get('--input'),
            curve: get('--curve'), off: get('--off'), accent: get('--accent'),
            snap: { 1: get('--snap-1'), 2: get('--snap-2'), 3: get('--snap-3'), 4: get('--snap-4'), 6: get('--snap-6'), 8: get('--snap-8'), 12: get('--snap-12'), 16: get('--snap-16') },
        };
        overviewImage = null;
    }
    readColors();
    matchMedia('(prefers-color-scheme: dark)').addEventListener('change', () => { readColors(); requestDraw(); });

    // The spectrogram's colours: quiet is see-through, then blue, purple, orange, yellow.
    const ramp = (() => {
        const stops = [[30, 60, 160], [130, 60, 170], [225, 95, 60], [250, 215, 90]];
        const lut = new Uint8ClampedArray(256 * 4);
        for (let i = 0; i < 256; i++) {
            const t = Math.pow(i / 255, 1.8); // a busy song is loud most of the time: keep its peaks apart
            const p = t * (stops.length - 1);
            const k = Math.min(stops.length - 2, Math.floor(p));
            const f = p - k;
            for (let c = 0; c < 3; c++)
                lut[i * 4 + c] = stops[k][c] + (stops[k + 1][c] - stops[k][c]) * f;
            lut[i * 4 + 3] = Math.min(255, Math.pow(t, 0.8) * 300);
        }
        return lut;
    })();

    function fit(canvas) {
        const ratio = window.devicePixelRatio || 1;
        const rect = canvas.getBoundingClientRect();
        const width = Math.max(1, Math.round(rect.width * ratio));
        const height = Math.max(1, Math.round(rect.height * ratio));
        if (canvas.width !== width || canvas.height !== height) {
            canvas.width = width;
            canvas.height = height;
        }
        const g = canvas.getContext('2d');
        g.setTransform(ratio, 0, 0, ratio, 0, 0);
        return { g, w: rect.width, h: rect.height };
    }

    function resize() {
        overviewImage = null;
        clampView();
        requestDraw();
    }
    window.addEventListener('resize', resize);

    function requestDraw() {
        if (drawQueued || !report)
            return;
        drawQueued = true;
        requestAnimationFrame(() => {
            drawQueued = false;
            draw();
        });
    }

    function clampView() {
        if (!report)
            return;
        view.span = Math.min(Math.max(view.span, 300), report.duration + 2000);
        view.start = Math.min(Math.max(view.start, -1000), report.duration + 1000 - view.span);
    }

    const now = () => player.currentTime * 1000;

    function draw() {
        if (!report || $('viewer').hidden)
            return;
        drawOverview();
        drawTimeline();
        const t = now();
        $('clock').textContent = clockText(t);
        $('where').textContent = positionText(t);
        $('readout').textContent = readout(hover ?? t, hover !== null);
    }

    function drawOverview() {
        const { g, w, h } = fit(overview);
        if (!overviewImage || overviewImage.width !== overview.width) {
            // Heat: the onset strength's mean over each column (where the song is busy).
            const image = document.createElement('canvas');
            image.width = overview.width;
            image.height = overview.height;
            const ig = image.getContext('2d');
            const columns = image.width;
            const s = report.strength;
            const sums = new Float32Array(columns);
            for (let f = 0; f < s.values.length; f++) {
                const column = Math.floor(((s.first + f * 1000 / s.rate) / report.duration) * columns);
                if (column >= 0 && column < columns)
                    sums[column] += s.values[f];
            }
            const perColumn = s.values.length / columns;
            // smooth a little so the hot spots read as sections
            const heat = new Float32Array(columns);
            const radius = Math.max(1, Math.round(columns / 300));
            for (let c = 0; c < columns; c++) {
                let total = 0;
                let n = 0;
                for (let d = -radius; d <= radius; d++) {
                    if (c + d >= 0 && c + d < columns) { total += sums[c + d]; n++; }
                }
                heat[c] = total / n / Math.max(1, perColumn) / 255;
            }
            const top = Math.max(1e-6, ...heat);
            ig.fillStyle = colors.accent;
            for (let c = 0; c < columns; c++) {
                const v = heat[c] / top;
                ig.globalAlpha = 0.06 + 0.85 * v * v;
                ig.fillRect(c, image.height * (1 - v) * 0.6, 1, image.height);
            }
            overviewImage = image;
        }
        g.clearRect(0, 0, w, h);
        g.drawImage(overviewImage, 0, 0, w, h);

        const x = (ms) => (ms / report.duration) * w;
        g.strokeStyle = colors.muted;
        g.globalAlpha = 0.8;
        for (const segment of report.segments.slice(1)) {
            g.beginPath();
            g.moveTo(x(segment.start) + 0.5, 0);
            g.lineTo(x(segment.start) + 0.5, h);
            g.stroke();
        }
        g.globalAlpha = 1;
        g.strokeStyle = colors.text;
        g.lineWidth = 1.5;
        const left = Math.max(0, x(view.start));
        const right = Math.min(w, x(view.start + view.span));
        g.strokeRect(left + 0.75, 0.75, Math.max(3, right - left) - 1.5, h - 1.5);
        g.fillStyle = colors.text;
        g.fillRect(x(now()) - 1, 0, 2, h);
    }

    // Lanes of the timeline, top to bottom.
    const lanes = { ruler: [0, 20], spectrum: [22, 132], strength: [136, 246], onsets: [250, 334] };

    function drawTimeline() {
        const { g, w, h } = fit(timeline);
        g.clearRect(0, 0, w, h);
        const pps = w / view.span;
        const x = (ms) => (ms - view.start) * pps;

        drawSpectrum(g, w, pps);
        drawGrid(g, w, h, pps, x);
        drawStrength(g, w, pps);
        drawOnsets(g, w, pps, x);

        // lane names
        g.font = '11px system-ui, sans-serif';
        for (const [name, [top]] of [['spectrum (low → high)', lanes.spectrum], ['onset strength', lanes.strength], ['onsets, on their tick', lanes.onsets]]) {
            const width = g.measureText(name).width + 8;
            g.globalAlpha = 0.75;
            g.fillStyle = colors.input;
            g.fillRect(2, top + 2, width, 15);
            g.globalAlpha = 1;
            g.fillStyle = colors.muted;
            g.fillText(name, 6, top + 13);
        }

        const playhead = x(now());
        if (playhead >= -2 && playhead <= w + 2) {
            g.fillStyle = colors.text;
            g.fillRect(playhead - 1, 0, 2, h);
        }
        if (hover !== null) {
            g.globalAlpha = 0.35;
            g.fillStyle = colors.text;
            g.fillRect(x(hover) - 0.5, lanes.spectrum[0], 1, h - lanes.spectrum[0]);
            g.globalAlpha = 1;
        }
    }

    function drawSpectrum(g, w, pps) {
        const s = report.spectrum;
        const [top, bottom] = lanes.spectrum;
        const frames = s.values.length / s.bands;
        const columns = Math.max(1, Math.round(w));
        const image = new ImageData(columns, s.bands);
        const msPerColumn = view.span / columns;
        for (let c = 0; c < columns; c++) {
            const t0 = view.start + c * msPerColumn;
            let f0 = Math.floor((t0 - s.first) * s.rate / 1000);
            let f1 = Math.floor((t0 + msPerColumn - s.first) * s.rate / 1000);
            if (f1 < 0 || f0 >= frames)
                continue;
            f0 = Math.max(0, f0);
            f1 = Math.min(frames - 1, Math.max(f0, f1));
            for (let b = 0; b < s.bands; b++) {
                let v = 0;
                for (let f = f0; f <= f1; f++)
                    v = Math.max(v, s.values[f * s.bands + b]);
                const p = ((s.bands - 1 - b) * columns + c) * 4; // the lowest band at the bottom
                image.data[p] = ramp[v * 4];
                image.data[p + 1] = ramp[v * 4 + 1];
                image.data[p + 2] = ramp[v * 4 + 2];
                image.data[p + 3] = ramp[v * 4 + 3];
            }
        }
        const scratch = drawSpectrum.canvas || (drawSpectrum.canvas = document.createElement('canvas'));
        scratch.width = columns;
        scratch.height = s.bands;
        scratch.getContext('2d').putImageData(image, 0, 0);
        g.imageSmoothingEnabled = false;
        g.drawImage(scratch, 0, top, w, bottom - top);
        g.imageSmoothingEnabled = true;
    }

    function drawGrid(g, w, h, pps, x) {
        const top = lanes.spectrum[0];
        const end = view.start + view.span;
        g.font = '11px system-ui, sans-serif';
        const segments = report.segments;
        for (let i = 0; i < segments.length; i++) {
            const s = segments[i];
            const from = Math.max(view.start, i === 0 ? -Infinity : s.start);
            const to = Math.min(end, i + 1 < segments.length ? segments[i + 1].start : Infinity);
            if (from >= to)
                continue;
            const beatPx = s.beat * pps;
            const barPx = beatPx * s.meter;
            // Bars only, every `every` bars, when they're too close to tell apart.
            let every = 1;
            while (barPx * every < 14) every *= 2;
            let labelEvery = 1;
            while (barPx * labelEvery < 34) labelEvery *= 2;
            const subs = [16, 8, 4, 2, 12, 6, 3].filter((d) => beatPx / d >= (d % 3 === 0 ? 11 : 8));
            const firstBeat = Math.floor((from - s.start) / s.beat);
            const lastBeat = Math.ceil((to - s.start) / s.beat);
            for (let b = firstBeat; b <= lastBeat; b++) {
                const t = s.start + b * s.beat;
                const isBar = ((b % s.meter) + s.meter) % s.meter === 0;
                const bar = Math.floor(b / s.meter);
                if (t >= from - s.beat && t <= to) {
                    for (const d of subs) {
                        for (let k = 1; k < d; k++) {
                            // drawn once, in its coarsest colour: 2/4 is a 1/2, 3/6 a 1/2, 2/6 a 1/3…
                            if (subs.some((c) => c < d && d % c === 0 && (k * c) % d === 0))
                                continue;
                            const st = t + (k * s.beat) / d;
                            if (st < from || st > to) continue;
                            line(g, x(st), top, h, colors.snap[d], d % 3 === 0 ? 0.55 : 0.45, 1, d % 3 === 0);
                        }
                    }
                }
                if (t < from || t > to)
                    continue;
                if (isBar && ((bar % every) + every) % every === 0) {
                    line(g, x(t), 0, h, colors.snap[1], barPx >= 40 ? 0.85 : 0.35, barPx >= 40 ? 1.5 : 1);
                    if (((bar % labelEvery) + labelEvery) % labelEvery === 0) {
                        g.fillStyle = colors.muted;
                        g.fillText(String(s.barBase + bar + 1), x(t) + 3, 13);
                    }
                } else if (!isBar && beatPx >= 6) {
                    line(g, x(t), top, h, colors.snap[1], 0.4, 1);
                }
            }
            if (i > 0 && s.start >= view.start && s.start <= end) {
                g.fillStyle = colors.accent;
                g.fillRect(x(s.start) - 1, 0, 2, h);
                const label = `${+s.bpm.toFixed(2)} BPM`;
                g.fillStyle = colors.text;
                g.fillText(label, x(s.start) + 4, 13);
            }
        }
    }

    function line(g, at, top, bottom, color, alpha, width, dashed = false) {
        g.globalAlpha = alpha;
        g.strokeStyle = color;
        g.lineWidth = width;
        if (dashed) g.setLineDash([3, 3]);
        g.beginPath();
        g.moveTo(Math.round(at) + 0.5, top);
        g.lineTo(Math.round(at) + 0.5, bottom);
        g.stroke();
        if (dashed) g.setLineDash([]);
        g.globalAlpha = 1;
    }

    function drawStrength(g, w, pps) {
        const s = report.strength;
        const [top, bottom] = lanes.strength;
        const height = bottom - top - 4;
        const y = (v) => bottom - Math.min(1, v / 255) * height;
        const frameMs = 1000 / s.rate;
        g.beginPath();
        g.moveTo(0, bottom);
        if (frameMs * pps >= 1.5) {
            // zoomed in: through every frame
            const f0 = Math.max(0, Math.floor((view.start - s.first) / frameMs) - 1);
            const f1 = Math.min(s.values.length - 1, Math.ceil((view.start + view.span - s.first) / frameMs) + 1);
            for (let f = f0; f <= f1; f++)
                g.lineTo((s.first + f * frameMs - view.start) * pps, y(s.values[f]));
            g.lineTo((s.first + f1 * frameMs - view.start) * pps, bottom);
        } else {
            // zoomed out: each column's highest frame
            for (let c = 0; c <= w; c++) {
                const f0 = Math.max(0, Math.floor((view.start + c / pps - s.first) / frameMs));
                const f1 = Math.min(s.values.length - 1, Math.floor((view.start + (c + 1) / pps - s.first) / frameMs));
                let v = 0;
                for (let f = f0; f <= f1; f++)
                    v = Math.max(v, s.values[f]);
                g.lineTo(c, y(v));
            }
            g.lineTo(w, bottom);
        }
        g.closePath();
        g.globalAlpha = 0.3;
        g.fillStyle = colors.curve;
        g.fill();
        g.globalAlpha = 0.95;
        g.strokeStyle = colors.curve;
        g.lineWidth = 1.2;
        g.stroke();
        g.globalAlpha = 1;
    }

    // The first onset drawn at or after `ms` (onsets are sorted by where they're drawn).
    function firstOnsetFrom(ms) {
        const onsets = report.onsets;
        let lo = 0;
        let hi = onsets.length;
        while (lo < hi) {
            const mid = (lo + hi) >> 1;
            if (onsets[mid].x < ms) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    function drawOnsets(g, w, pps, x) {
        const [top, bottom] = lanes.onsets;
        const middle = (top + bottom) / 2 + 4;
        const onsets = report.onsets;
        const from = firstOnsetFrom(view.start - 100);
        const to = firstOnsetFrom(view.start + view.span + 100);
        const dense = to - from > w / 5;
        for (let i = from; i < to; i++) {
            const o = onsets[i];
            const color = o.onTick ? colors.snap[o.divisor] || colors.off : colors.off;
            const strength = Math.min(1, o.strength);
            if (dense) {
                const half = 4 + 26 * strength;
                g.globalAlpha = o.onTick ? 0.55 + 0.45 * strength : 0.5;
                g.fillStyle = color;
                g.fillRect(Math.round(x(o.x)) - 0.5, middle - half, 1.5, half * 2);
                continue;
            }
            const at = x(o.x);
            const heard = x(o.time);
            const radius = 3 + 9 * Math.sqrt(strength);
            if (Math.abs(heard - at) >= 1.5) {
                // a line back to where it was heard
                g.globalAlpha = 0.8;
                g.strokeStyle = color;
                g.lineWidth = 1.5;
                g.beginPath();
                g.moveTo(heard, middle - radius - 6);
                g.lineTo(heard, middle - radius - 1);
                g.lineTo(at, middle - radius - 1);
                g.stroke();
            }
            g.globalAlpha = 1;
            g.beginPath();
            g.arc(at, middle, radius, 0, Math.PI * 2);
            if (o.onTick) {
                g.fillStyle = color;
                g.fill();
            } else {
                g.strokeStyle = colors.off;
                g.lineWidth = 2;
                g.stroke();
            }
        }
        g.globalAlpha = 1;
    }

    function nearestOnset(ms, withinMs) {
        const onsets = report.onsets;
        const i = firstOnsetFrom(ms);
        let best = null;
        for (const j of [i - 1, i]) {
            const o = onsets[j];
            if (o && Math.abs(o.x - ms) <= withinMs && (!best || Math.abs(o.x - ms) < Math.abs(best.x - ms)))
                best = o;
        }
        return best;
    }

    function readout(ms, hovering) {
        const parts = [clockText(ms), positionText(ms)];
        if (hovering) {
            const onset = nearestOnset(ms, 8 * view.span / Math.max(1, timeline.clientWidth));
            if (onset) {
                const late = onset.residual >= 0 ? `${onset.residual.toFixed(1)} ms late` : `${(-onset.residual).toFixed(1)} ms early`;
                parts.push(onset.onTick
                    ? `onset on ${divisorName[onset.divisor]}, strength ${Math.round(onset.strength * 100)}%, heard ${late}`
                    : `onset off the grid (heard ${late} for its nearest ${divisorName[onset.divisor]} tick), strength ${Math.round(onset.strength * 100)}%`);
            }
        }
        return parts.join(' · ');
    }

    // ---- moving around -------------------------------------------------------------------------------------------

    const follow = $('follow');

    function zoom(factor, anchorMs) {
        const anchor = anchorMs ?? (follow.checked ? now() : view.start + view.span / 2);
        const at = (anchor - view.start) / view.span;
        view.span *= factor;
        clampView();
        view.start = anchor - at * view.span;
        clampView();
        requestDraw();
    }

    function pan(ms) {
        follow.checked = false;
        view.start += ms;
        clampView();
        requestDraw();
    }

    function seek(ms) {
        player.currentTime = Math.max(0, Math.min(report.duration, ms)) / 1000;
        resetClicks();
        if (!follow.checked && (ms < view.start || ms > view.start + view.span)) {
            view.start = ms - view.span * 0.3;
            clampView();
        }
        requestDraw();
    }

    const timeAt = (event, canvas) => {
        const rect = canvas.getBoundingClientRect();
        return view.start + ((event.clientX - rect.left) / rect.width) * view.span;
    };

    timeline.addEventListener('wheel', (event) => {
        if (!report) return;
        event.preventDefault();
        const sideways = Math.abs(event.deltaX) > Math.abs(event.deltaY) || event.shiftKey;
        const pixels = event.deltaMode === 1 ? 16 : 1;
        if (sideways)
            pan(((event.shiftKey ? event.deltaY : event.deltaX) * pixels * view.span) / timeline.clientWidth);
        else
            zoom(Math.exp(event.deltaY * pixels * 0.0015), follow.checked && !player.paused ? now() : timeAt(event, timeline));
    }, { passive: false });

    let drag = null;
    timeline.addEventListener('pointerdown', (event) => {
        if (!report || event.button !== 0) return;
        timeline.focus();
        drag = { x: event.clientX, start: view.start, moved: false };
        timeline.setPointerCapture(event.pointerId);
    });
    timeline.addEventListener('pointermove', (event) => {
        if (!report) return;
        if (drag) {
            if (Math.abs(event.clientX - drag.x) > 3) {
                drag.moved = true;
                timeline.classList.add('dragging');
                follow.checked = false;
            }
            if (drag.moved) {
                view.start = drag.start - ((event.clientX - drag.x) / timeline.clientWidth) * view.span;
                clampView();
            }
        }
        hover = timeAt(event, timeline);
        requestDraw();
    });
    timeline.addEventListener('pointerup', (event) => {
        if (drag && !drag.moved)
            seek(timeAt(event, timeline));
        drag = null;
        timeline.classList.remove('dragging');
    });
    timeline.addEventListener('pointerleave', () => { hover = null; requestDraw(); });

    let overviewDrag = null;
    function overviewTime(event) {
        const rect = overview.getBoundingClientRect();
        return ((event.clientX - rect.left) / rect.width) * report.duration;
    }
    overview.addEventListener('pointerdown', (event) => {
        if (!report || event.button !== 0) return;
        overviewDrag = { x: event.clientX, moved: false };
        overview.setPointerCapture(event.pointerId);
        follow.checked = false;
        view.start = overviewTime(event) - view.span / 2;
        clampView();
        requestDraw();
    });
    overview.addEventListener('pointermove', (event) => {
        if (!overviewDrag) return;
        if (Math.abs(event.clientX - overviewDrag.x) > 3) overviewDrag.moved = true;
        view.start = overviewTime(event) - view.span / 2;
        clampView();
        requestDraw();
    });
    overview.addEventListener('pointerup', (event) => {
        if (overviewDrag && !overviewDrag.moved)
            seek(overviewTime(event));
        overviewDrag = null;
    });

    $('zoom-in').addEventListener('click', () => zoom(0.5));
    $('zoom-out').addEventListener('click', () => zoom(2));
    follow.addEventListener('change', () => { if (follow.checked) keepInView(); requestDraw(); });

    // One beat (or bar) of the timing section the playhead is in.
    function step(direction, bars) {
        const segment = report.segments[segmentIndexAt(now())];
        const length = segment.beat * (bars ? segment.meter : 1);
        const beats = (now() - segment.start) / length;
        const snapped = direction > 0 ? Math.floor(beats + 1e-6) + 1 : Math.ceil(beats - 1e-6) - 1;
        seek(segment.start + snapped * length);
    }

    document.addEventListener('keydown', (event) => {
        if (!report || $('viewer').hidden || event.ctrlKey || event.metaKey || event.altKey)
            return;
        const tag = event.target.tagName;
        if (tag === 'INPUT' || tag === 'SELECT' || tag === 'TEXTAREA')
            return;
        switch (event.key) {
            case ' ': togglePlay(); break;
            case 'ArrowRight': step(1, event.shiftKey); break;
            case 'ArrowLeft': step(-1, event.shiftKey); break;
            case '+': case '=': zoom(0.5); break;
            case '-': case '_': zoom(2); break;
            case 'f': case 'F': follow.checked = !follow.checked; if (follow.checked) keepInView(); requestDraw(); break;
            case 'Home': seek(0); break;
            default: return;
        }
        event.preventDefault();
    });

    // ---- playing -------------------------------------------------------------------------------------------------

    let audio = null; // Web Audio: the song is routed through it so the clicks share its timing
    let buses = null; // a volume for the song, the beat clicks and the onset clicks

    function ensureAudio() {
        if (audio)
            return audio;
        try {
            const context = new AudioContext();
            const bus = () => { const gain = context.createGain(); gain.connect(context.destination); return gain; };
            buses = { song: bus(), beats: bus(), onsets: bus() };
            context.createMediaElementSource(player).connect(buses.song);
            audio = context;
            applyVolumes();
        } catch {
            audio = null;
            buses = null;
        }
        return audio;
    }

    // ---- volumes -------------------------------------------------------------------------------------------------

    // Sliders go 0–100; the gain follows the square, which sounds closer to even steps. The clicks' default (60) is
    // their designed loudness, so they can go a little under 3× louder.
    const volumes = { song: $('vol-song'), beats: $('vol-beats'), onsets: $('vol-onsets') };
    const loudness = { song: 100, beats: 60, onsets: 60 };
    const gainOf = (name) => (Number(volumes[name].value) / loudness[name]) ** 2;

    function applyVolumes() {
        for (const name of Object.keys(volumes))
            volumes[name].title = `${volumes[name].value}%`;
        if (!buses) {
            player.volume = Math.min(1, gainOf('song')); // without Web Audio, the song's own volume
            return;
        }
        player.volume = 1; // the song's bus sets it instead
        for (const name of Object.keys(buses))
            buses[name].gain.setTargetAtTime(gainOf(name), audio.currentTime, 0.015);
    }

    try {
        const saved = JSON.parse(localStorage.getItem('taiko.volumes') || '{}');
        for (const name of Object.keys(volumes))
            if (Number.isFinite(saved[name]))
                volumes[name].value = String(Math.max(0, Math.min(100, saved[name])));
    } catch {
        // a bad saved value: the defaults
    }
    applyVolumes();

    for (const [name, slider] of Object.entries(volumes)) {
        slider.addEventListener('input', () => {
            // Turning a click's volume up turns its clicks on.
            const toggle = name === 'beats' ? $('click-beats') : name === 'onsets' ? $('click-onsets') : null;
            if (toggle && !toggle.checked && Number(slider.value) > 0) {
                toggle.checked = true;
                resetClicks();
            }
            applyVolumes();
            try {
                localStorage.setItem('taiko.volumes', JSON.stringify(
                    Object.fromEntries(Object.entries(volumes).map(([n, s]) => [n, Number(s.value)]))));
            } catch {
                // private browsing: not remembered
            }
        });
    }

    function togglePlay() {
        if (player.paused) play(); else pause();
    }

    async function play() {
        if (!report) return;
        const context = ensureAudio();
        if (context && context.state !== 'running')
            await context.resume().catch(() => {});
        resetClicks();
        await player.play().catch((error) => showError(`The browser couldn't play the song: ${error.message}`));
    }

    function pause() {
        player.pause();
    }

    $('play').addEventListener('click', togglePlay);
    // Clicks are scheduled on a timer of their own: animation frames stop while the tab is in the background.
    let clickTimer = null;
    player.addEventListener('play', () => {
        $('play').textContent = '❚❚';
        $('play').setAttribute('aria-label', 'Pause');
        clearInterval(clickTimer);
        clickTimer = setInterval(scheduleClicks, 25);
        tick();
    });
    player.addEventListener('pause', () => {
        $('play').textContent = '▶';
        $('play').setAttribute('aria-label', 'Play');
        clearInterval(clickTimer);
        requestDraw();
    });
    player.addEventListener('seeked', () => { resetClicks(); requestDraw(); });
    $('speed').addEventListener('change', () => { player.playbackRate = Number($('speed').value); resetClicks(); });

    function keepInView() {
        view.start = now() - view.span * 0.3;
        clampView();
    }

    function tick() {
        if (player.paused || !report)
            return;
        if (follow.checked)
            keepInView();
        draw();
        requestAnimationFrame(tick);
    }

    // ---- clicks --------------------------------------------------------------------------------------------------

    // Scheduled a little ahead of the playhead on the song's own clock (through Web Audio), so they land on time.
    let scheduledTo = null;
    const resetClicks = () => { scheduledTo = null; };
    $('click-beats').addEventListener('change', resetClicks);
    $('click-onsets').addEventListener('change', resetClicks);

    function scheduleClicks() {
        const beats = $('click-beats').checked;
        const onsets = $('click-onsets').checked;
        if (!report || player.paused || !audio || !buses || audio.state !== 'running' || (!beats && !onsets))
            return;
        const at = now();
        const rate = player.playbackRate || 1;
        const horizon = at + 150 * rate;
        if (scheduledTo === null || scheduledTo < at - 60 || scheduledTo > horizon + 1000)
            scheduledTo = at;
        if (horizon <= scheduledTo)
            return;
        const base = audio.currentTime;
        const when = (ms) => base + Math.max(0, ms - at) / 1000 / rate;

        if (beats) {
            const segments = report.segments;
            for (let i = 0; i < segments.length; i++) {
                const s = segments[i];
                const from = Math.max(scheduledTo, i === 0 ? -Infinity : s.start);
                const to = Math.min(horizon, i + 1 < segments.length ? segments[i + 1].start : Infinity);
                if (from >= to) continue;
                for (let b = Math.floor((from - s.start) / s.beat); s.start + b * s.beat <= to; b++) {
                    const t = s.start + b * s.beat;
                    if (t <= from || t > to) continue;
                    const bar = ((b % s.meter) + s.meter) % s.meter === 0;
                    blip(buses.beats, when(t), bar ? 1760 : 1175, bar ? 0.32 : 0.22, 'sine', 0.035);
                }
            }
        }
        if (onsets) {
            const ticks = report.ticks;
            let lo = 0;
            let hi = ticks.length;
            while (lo < hi) { const mid = (lo + hi) >> 1; if (ticks[mid].time <= scheduledTo) lo = mid + 1; else hi = mid; }
            for (let i = lo; i < ticks.length && ticks[i].time <= horizon; i++)
                blip(buses.onsets, when(ticks[i].time), 3200, 0.06 + 0.2 * Math.min(1, ticks[i].strength), 'triangle', 0.018);
        }
        scheduledTo = horizon;
    }

    function blip(bus, when, frequency, volume, type, length) {
        const oscillator = audio.createOscillator();
        const gain = audio.createGain();
        oscillator.type = type;
        oscillator.frequency.value = frequency;
        gain.gain.setValueAtTime(volume, when);
        gain.gain.exponentialRampToValueAtTime(0.0001, when + length);
        oscillator.connect(gain).connect(bus);
        oscillator.start(when);
        oscillator.stop(when + length + 0.01);
    }

    // ---- hub -----------------------------------------------------------------------------------------------------

    const hub = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/browser')
        .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
        .build();

    hub.on('Agent', renderAgent);
    hub.on('Progress', (progress) => route(progress.jobId, () => { if (stageText[progress.stage]) setStage(stageText[progress.stage]); }));
    hub.on('Finished', (result) => route(result.jobId, () => finished(result.seconds)));
    hub.on('Failed', (jobId, message) => route(jobId, () => failed(message)));
    hub.onreconnecting(() => { $('pc-status').textContent = 'Reconnecting to the site…'; $('pc-status').className = 'status warn'; });
    hub.onreconnected(() => catchUp());
    hub.onclose(() => { $('pc-status').textContent = 'Lost the connection to the site: reload the page.'; $('pc-status').className = 'status error'; });

    async function start() {
        try {
            await hub.start();
        } catch {
            $('pc-status').textContent = 'Can\'t reach the site: retrying…';
            setTimeout(start, 5000);
        }
    }
    start();
})();
