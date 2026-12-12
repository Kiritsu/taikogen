// The analysis page: sends a song to the person's PC to analyse (the timing, onset detection and grid snapping that
// generation starts from), then draws the report on a timeline that zooms from the whole song down to single hits,
// with the song playing from this browser. The PC does the work; the site only passes messages and files along.
// It also reads the timing for the person (is it right? what would fix it?), lets them try another timing at once,
// and hands the song and the timing they settle on to the generator page.
(() => {
    'use strict';

    const $ = (id) => document.getElementById(id);
    const element = $('player'); // the song, played by the browser's <audio> element
    let player = element;          // what plays it: the element, or `exact` (sample-locked playback)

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
        if (waiting && song && !busy && canAnalyse()) {
            waiting = false;
            analyse();
        }
        updateAnalyse();
        renderMaps();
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
    let maps = [];        // beatmaps to compare the analysis with, sent with the song: { name, file } each
    let mapsFrom = null;  // the beatmap set (.osz) they came from, if they did
    let busy = false;
    let waiting = false;  // a song chosen before the PC was connected: analysed when it is
    let pending = null;   // the analysis waited for: { id, request, mapNames }
    let early = [];       // hub messages that came before the upload's answer said which analysis is ours

    const songPattern = /\.(mp3|ogg|wav)$/i;
    const audioTypes = { mp3: 'audio/mpeg', ogg: 'audio/ogg', wav: 'audio/wav' };
    const baseName = (path) => path.split(/[\\/]/).pop();
    // What the site takes (JobLimits): at most 16 maps, each under 4 MB, all of them under 16 MB.
    const maxMaps = 16;
    const maxMapBytes = 4 * 1024 * 1024;
    const maxMapsBytes = 16 * 1024 * 1024;
    const canReadMaps = () => (agent.agent?.features || []).includes('maps');

    // A song, a beatmap set (.osz: its song and its maps) or beatmaps (.osu) to compare with, in any mix: a new song
    // comes without the last one's maps, maps alone are for the song chosen.
    async function chooseFiles(list) {
        const files = [...(list || [])];
        if (!files.length)
            return;
        showError('');
        let newSong = files.find((f) => songPattern.test(f.name)) || null;
        let newMaps = files.filter((f) => /\.osu$/i.test(f.name)).map((file) => ({ name: file.name, file }));
        let from = null;
        const set = files.find((f) => /\.osz$/i.test(f.name));
        if (set) {
            try {
                const unpacked = await unpackSet(set);
                newSong = newSong || unpacked.song;
                newMaps = [...unpacked.maps, ...newMaps];
                from = set.name;
            } catch (error) {
                return showError(`${set.name} couldn't be opened: ${error.message}.`);
            }
            if (!newSong && !song)
                return showError(`${set.name} has no song in it: choose the song too.`);
        }
        if (!newSong && !newMaps.length)
            return showError('Choose a song (.mp3, .ogg, .wav), a beatmap set (.osz) or beatmaps (.osu).');

        if (newSong)
            setSong(newSong);
        if (newSong || newMaps.length) {
            maps = withinLimits(newMaps);
            mapsFrom = from;
        }
        renderMaps();
        if (!song)
            return setStage('Now choose the song these maps play.');
        waiting = !canAnalyse();
        if (!waiting)
            analyse();
        updateAnalyse();
    }

    // The song (the biggest sound file) and the .osu files of a beatmap set.
    async function unpackSet(file) {
        const entries = await window.taikoOsz.entries(file);
        const found = [];
        for (const entry of entries.filter((e) => /\.osu$/i.test(e.name)).sort((a, b) => a.name.localeCompare(b.name))) {
            const name = baseName(entry.name);
            found.push({ name, file: new File([await entry.read()], name), size: entry.size });
        }
        const audio = entries.filter((e) => songPattern.test(e.name)).sort((a, b) => b.size - a.size)[0];
        let set = null;
        if (audio) {
            const name = baseName(audio.name);
            set = new File([await audio.read()], name, { type: audioTypes[name.split('.').pop().toLowerCase()] || '' });
        }
        return { song: set, maps: found };
    }

    function withinLimits(list) {
        const kept = [];
        let total = 0;
        for (const map of list) {
            if (kept.length >= maxMaps || map.file.size > maxMapBytes || total + map.file.size > maxMapsBytes)
                continue;
            kept.push(map);
            total += map.file.size;
        }
        if (kept.length < list.length)
            showError(`Only ${kept.length} of the ${list.length} maps are sent along: the site takes ${maxMaps} at most, each under 4 MB.`);
        return kept;
    }

    function setSong(file) {
        song = file;
        if (songUrl)
            URL.revokeObjectURL(songUrl);
        songUrl = URL.createObjectURL(file);
        pause();
        element.src = songUrl;
        exact.unload();
        if (player === exact)
            decodeSong();
        $('drop-label').textContent = `${file.name} · ${(file.size / 1024 / 1024).toFixed(1)} MB`;
        $('drop').classList.add('chosen');
        $('bpm').value = '';
        $('offset').value = '';
        $('viewer').hidden = true;
        report = null;
        trial = null;
        loop = null;
        looping = false;
    }

    // Which maps go along with the song, and a way to drop them.
    function renderMaps() {
        const line = $('maps-line');
        line.replaceChildren();
        line.hidden = !maps.length;
        if (!maps.length)
            return;
        line.append(maps.length === 1 && !mapsFrom
            ? `Compared with ${maps[0].name}. `
            : `Compared with ${maps.length} map${maps.length === 1 ? '' : 's'}${mapsFrom ? ` from ${mapsFrom}` : ''}. `);
        if (agent.online && !canReadMaps())
            line.append('The agent on your PC is too old to read them: download it again from the ', link('/', 'Generate page'), ' and restart it. ');
        const remove = document.createElement('button');
        remove.type = 'button';
        remove.className = 'link';
        remove.textContent = 'Analyse without them';
        remove.addEventListener('click', () => {
            maps = [];
            mapsFrom = null;
            renderMaps();
            if (song && report && canAnalyse())
                analyse();
        });
        line.append(remove);
    }

    $('audio').addEventListener('change', (event) => { chooseFiles(event.target.files); event.target.value = ''; });
    $('add-maps').addEventListener('change', (event) => { chooseFiles(event.target.files); event.target.value = ''; });
    const drop = $('drop');
    drop.addEventListener('dragover', (event) => { event.preventDefault(); drop.classList.add('over'); });
    drop.addEventListener('dragleave', () => drop.classList.remove('over'));
    drop.addEventListener('drop', (event) => {
        event.preventDefault();
        drop.classList.remove('over');
        chooseFiles(event.dataTransfer.files);
    });

    function updateAnalyse() {
        for (const button of document.querySelectorAll('#recent-list button:not(.secondary)'))
            button.disabled = busy;
        $('analyse').disabled = !song || busy || !canAnalyse();
        $('analyse').textContent = report ? 'Analyse again' : 'Analyse';
        $('trial-analyse').disabled = !song || busy || !canAnalyse() || (report !== null && !oneTempo());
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
        const sent = canReadMaps() ? maps : [];
        for (const map of sent)
            form.append('map', map.file, map.name);
        busy = true;
        pending = null;
        early = [];
        updateAnalyse();
        setStage(sent.length ? `Sending the song and ${sent.length} map${sent.length === 1 ? '' : 's'} to your PC…` : 'Sending the song to your PC…');
        try {
            const started = await upload('/api/analyses', form);
            pending = { id: started.jobId, request, mapNames: sent.map((m) => m.name), song, maps, mapsFrom };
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
        const { id, request, mapNames } = pending;
        const kept = pending;
        try {
            const result = await api(`/api/analyses/${id}/result`);
            if (!pending || pending.id !== id)
                return;
            load(result, request, mapNames);
            setStage(seconds === undefined ? 'Analysed on your PC.' : `Analysed in ${seconds.toFixed(1)} s on your PC.`, 'ok');
            remember(kept, result);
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
    let trial = null;  // a timing being tried by hand before analysing with it: { bpm, offset, segments }

    function bytes(base64) {
        const text = atob(base64);
        const values = new Uint8Array(text.length);
        for (let i = 0; i < text.length; i++)
            values[i] = text.charCodeAt(i);
        return values;
    }

    // Timing sections ready to draw from: { start, bpm, meter } each, in order.
    function timingOf(list) {
        const segments = list.map((s) => ({ start: s.start, bpm: s.bpm, meter: s.meter, beat: 60000 / s.bpm, barBase: 0 }));
        for (let i = 1; i < segments.length; i++) {
            const previous = segments[i - 1];
            const bars = (segments[i].start - previous.start) / previous.beat / previous.meter;
            segments[i].barBase = previous.barBase + Math.ceil(bars - 1e-6);
        }
        return segments;
    }

    // `request` is the timing set by hand the analysis was asked for: { bpm, offsetMs }, either missing; `mapNames`
    // the files of the maps sent with the song, in their order.
    function load(raw, request = {}, mapNames = []) {
        const onsets = raw.onsets.map((o) => ({
            time: o.timeMs,
            strength: o.strength,
            // where the PC snapped it; the fields below are where it sits on the grid shown (the same, but for a trial)
            analysed: { tick: o.snappedMs, divisor: o.divisor, residual: o.residualMs, onTick: o.onTick },
        }));
        const strengths = onsets.map((o) => o.strength).sort((a, b) => a - b);
        report = {
            raw,
            request,
            duration: Math.max(raw.durationMs, 1000),
            segments: timingOf(raw.timing.segments.map((s) => ({ start: s.startMs, bpm: s.bpm, meter: s.beatsPerMeasure }))),
            strength: { rate: raw.strength.frameRate, first: raw.strength.firstMs, values: bytes(raw.strength.values) },
            // the bar each frame's peak had to clear to be an onset, on the strength's scale (older agents: none)
            peaks: raw.peaks ? { threshold: bytes(raw.peaks.threshold), separation: raw.peaks.separationMs } : null,
            // each frame's lowest and highest sample, 128 for silence (older agents: none)
            waveform: raw.waveform ? { rate: raw.waveform.frameRate, values: bytes(raw.waveform.values) } : null,
            internals: raw.internals ?? null, // what timing detection weighed and decided (older agents: none)
            spectrum: { rate: raw.spectrum.frameRate, first: raw.spectrum.firstMs, bands: raw.spectrum.bands, values: bytes(raw.spectrum.values) },
            onsets,                                                     // sorted by where they're drawn (snapAll)
            byTime: [...onsets].sort((a, b) => a.time - b.time),       // sorted by when they were heard
            strongFrom: strengths.length ? strengths[Math.floor(strengths.length / 2)] : 0, // the stronger half of them
            ticks: [], offs: [], trend: [],
            maps: (raw.maps || []).map((m) => prepareMap(m, mapNames[m.index] ?? `map ${m.index + 1}`)),
        };
        trial = null;
        loop = null;
        looping = false;
        mapIndex = defaultMap();
        snapAll();
        view.start = 0;
        view.span = report.duration;
        $('viewer').hidden = false;
        layout();
        renderFacts();
        renderSections();
        renderTrial();
        renderVerdict();
        renderMap();
        renderLoop();
        resize();
        updateAnalyse();
        lineUp();
    }

    // ---- timing helpers ------------------------------------------------------------------------------------------

    const divisorName = { 1: '1/1', 2: '1/2', 3: '1/3', 4: '1/4', 6: '1/6', 8: '1/8', 12: '1/12', 16: '1/16' };

    // The grid shown, clicked and measured against: the analysis's, or the timing being tried.
    const grid = () => trial ? trial.segments : report.segments;

    function segmentIndexAt(ms, segments = grid()) {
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
        const segments = grid();
        const segment = segments[segmentIndexAt(ms, segments)];
        const beats = (ms - segment.start) / segment.beat;
        const bar = Math.floor(beats / segment.meter);
        const inBar = beats - bar * segment.meter;
        const beat = Math.floor(inBar);
        const tick = Math.round((inBar - beat) * 48);
        if (ms < segments[0].start - 1)
            return 'before the first beat';
        let text = `bar ${segment.barBase + bar + 1}, beat ${beat + 1}`;
        const g = gcd(tick, 48);
        if (tick > 0 && tick < 48 && 48 / g <= 16 && Math.abs((inBar - beat) * 48 - tick) * segment.beat / 48 < 2)
            text += ` + ${tick / g}/${48 / g}`;
        return text;
    }

    const signedMs = (ms) => `${ms > 0 ? '+' : ms < 0 ? '−' : ''}${Math.abs(ms).toFixed(0)} ms`;
    const bpmText = (bpm) => `${+bpm.toFixed(3)}`;

    // ---- snapping, as the PC does it ------------------------------------------------------------------------------

    // RhythmQuantizer's rule (src/TaikoMapper.Audio/Grid/RhythmQuantizer.cs), for a timing tried here: the nearest tick
    // of any of these divisors, labelled with the coarsest one it is on, and on the grid within 12 ms of it.
    const divisors = [1, 2, 3, 4, 6, 8, 12, 16];
    const onTickMs = 12;

    function snap(o, segment) {
        const beats = (o.time - segment.start) / segment.beat;
        let best = Infinity;
        let tickBeat = 0;
        let divisor = 1;
        for (const d of divisors) {
            const at = Math.round(beats * d) / d;
            const distance = Math.abs(beats - at);
            if (distance < best - 1e-9) {
                best = distance;
                tickBeat = at;
                divisor = d;
            }
        }
        o.tick = segment.start + tickBeat * segment.beat;
        o.divisor = divisor;
        o.residual = o.time - o.tick;
        o.onTick = Math.abs(o.residual) <= onTickMs;
    }

    // ---- reading the timing ----------------------------------------------------------------------------------------

    // The timing is judged by the stronger half of the onsets (kicks, snares, claps: what a beat is felt from) against
    // the grid's quarter beats, which nearly all of them sit on. Snapping can't show a grid a little off, as the fine
    // divisors catch every onset within a few ms; the quarter beats can, up to an eighth of a beat either way.
    // Measured on 400 ranked maps of the corpus with one timing point each, analysed on their human timing (and on it
    // moved by ±10/±20 ms, half a beat, ±0.01–0.05% BPM). A human offset is itself 3–10 ms from where the onsets put
    // the beat, so a few ms of shift is no news: a shift of 8 ms or more is found on 13% of ranked maps, 12 ms on 5%.
    // The detected grid is fitted to the onsets, so on it the shift is about 0: the shift says most about a timing tried
    // or set by hand. Where the strong hits are scattered (spread over 6 ms, a quarter of songs) it can't be trusted.
    const landingMs = 1;        // where a strong onset sits from its quarter beat on a well-timed map (median +0.9 ms)
    const shiftHintMs = 8;      // worth a hint
    const shiftWarnMs = 12;     // worth saying the grid is off
    const scatteredMs = 6;      // spread past which a shift or a drift gets no number
    const driftHintMs = 8;      // first third to last: on 3% of ranked maps
    const driftWarnMs = 12;     // on 1.5%
    const driftLinearMs = 20;   // past this, the quarter beats wrap and the drift's size and sign are lost
    const offbeatRatio = 1.25;  // the strong hits favour the half beat this much: on 2.5% of ranked maps, on 75% moved by half a beat
    const minStrong = 30;       // strong onsets needed to say anything

    const weightOf = (o) => Math.min(o.strength, 1.5) ** 2;

    // How early (−) or late (+) an onset is from the nearest quarter beat, less where strong onsets usually sit.
    function quarterError(ms, segment) {
        const quarter = segment.beat / 4;
        return ms - (segment.start + Math.round((ms - segment.start) / quarter) * quarter) - landingMs;
    }

    function weightedMedian(items, value) {
        const sorted = items.map((item) => [value(item), weightOf(item)]).sort((a, b) => a[0] - b[0]);
        const total = sorted.reduce((sum, [, w]) => sum + w, 0);
        let sum = 0;
        for (const [v, w] of sorted) {
            sum += w;
            if (sum >= total / 2)
                return v;
        }
        return NaN;
    }

    // Puts every onset on the grid shown (the PC's snaps for the analysis's grid, the same rule here for a trial), and
    // measures each against its quarter beats.
    function snapAll() {
        const segments = grid();
        for (const o of report.onsets) {
            const segment = segments[segmentIndexAt(o.time, segments)];
            if (trial)
                snap(o, segment);
            else
                Object.assign(o, o.analysed);
            o.x = o.onTick ? o.tick : o.time;
            o.err = quarterError(o.time, segment);
        }
        report.onsets.sort((a, b) => a.x - b.x);
        report.ticks = report.onsets.filter((o) => o.onTick).map((o) => ({ time: o.tick, strength: o.strength })).sort((a, b) => a.time - b.time);
        report.offs = report.byTime.filter((o) => !o.onTick);
        report.trend = trend();
    }

    // The strong onsets' error over time: a weighted median over 4 seconds, every quarter of a second.
    function trend() {
        const strong = report.byTime.filter((o) => o.strength >= report.strongFrom);
        const points = [];
        if (strong.length < 6)
            return points;
        let lo = 0;
        let hi = 0;
        for (let t = strong[0].time; t <= strong[strong.length - 1].time; t += 250) {
            while (lo < strong.length && strong[lo].time < t - 2000) lo++;
            while (hi < strong.length && strong[hi].time <= t + 2000) hi++;
            points.push({ t, err: hi - lo >= 6 ? weightedMedian(strong.slice(lo, hi), (o) => o.err) : null });
        }
        return points;
    }

    // Per timing section of the grid shown: how its strong onsets sit (see above), and how many onsets are on the grid.
    function measure() {
        const segments = grid();
        const sections = segments.map((segment, index) => ({ index, segment, onsets: 0, onTick: 0, strong: [] }));
        for (const o of report.byTime) {
            const section = sections[segmentIndexAt(o.time, segments)];
            section.onsets++;
            if (o.onTick)
                section.onTick++;
            if (o.strength >= report.strongFrom)
                section.strong.push(o);
        }
        for (const section of sections) {
            const { segment, strong } = section;
            if (strong.length < minStrong)
                continue;
            section.shift = weightedMedian(strong, (o) => o.err);
            section.spread = weightedMedian(strong, (o) => Math.abs(o.err - section.shift));

            // Drift: the first third against the last; a straight line through them is the tempo and offset to try.
            const first = strong[0].time;
            const third = (strong[strong.length - 1].time - first) / 3;
            const early = strong.filter((o) => o.time <= first + third);
            const late = strong.filter((o) => o.time >= first + 2 * third);
            if (early.length >= 15 && late.length >= 15 && third > 0) {
                const from = weightedMedian(early, (o) => o.err);
                const to = weightedMedian(late, (o) => o.err);
                const slope = (to - from) / (2 * third); // ms of error per ms of song, between the thirds' middles
                section.drift = to - from;
                section.fit = {
                    bpm: segment.bpm / (1 + slope),
                    offset: segment.start + from - slope * (first + third / 2 - segment.start),
                };
            }

            // On the beat or on the half beat: the stronger onsets' weight on each.
            let on = 0;
            let half = 0;
            for (const o of strong) {
                const quarter = ((Math.round((o.time - segment.start) / segment.beat * 4) % 4) + 4) % 4;
                if (quarter === 0) on += weightOf(o);
                else if (quarter === 2) half += weightOf(o);
            }
            section.offbeat = on > 0 ? half / on : half > 0 ? Infinity : 0;
        }
        return sections;
    }

    // What the timing looks like, in words, with a fix to try for each problem found.
    function renderVerdict() {
        const box = $('verdict');
        box.replaceChildren();
        const segments = grid();
        const sections = measure();
        const items = []; // { warn, text, fix: { label, bpm, offset } }
        const onsets = report.onsets.length;
        const onTick = report.onsets.filter((o) => o.onTick).length;
        const onGrid = onsets ? onTick / onsets : 0;
        const timing = report.raw.timing;

        if (segments.length === 1) {
            const section = sections[0];
            const segment = section.segment;
            if (section.shift === undefined) {
                items.push({ text: `Too few clear hits (${section.strong.length}) to measure the timing: listen to it with the beat clicks.` });
            } else {
                const clear = section.spread <= scatteredMs;
                if (section.offbeat >= offbeatRatio)
                    items.push({
                        warn: true,
                        text: 'The strongest hits fall between the beats more than on them: the grid may be half a beat off (or the song leans on its off-beats).',
                        fix: { label: 'Try half a beat later', bpm: segment.bpm, offset: segment.start + segment.beat / 2 },
                    });
                const drift = section.drift ?? 0;
                const shift = section.shift;
                const worth = Math.abs(drift) >= driftHintMs || Math.abs(shift) >= shiftHintMs;
                if (Math.abs(drift) >= driftHintMs) {
                    const exact = clear && Math.abs(drift) < driftLinearMs;
                    items.push({
                        warn: Math.abs(drift) >= driftWarnMs,
                        text: exact
                            ? `The hits drift ${Math.abs(drift).toFixed(0)} ms ${drift > 0 ? 'later' : 'earlier'} on the grid from the start of the song to the end: the tempo is a little ${drift > 0 ? 'fast' : 'slow'}.`
                            : 'The hits slide along the grid over the song: the tempo looks off. Listen with the beat clicks and nudge the BPM.',
                        fix: exact ? { label: `Try ${bpmText(section.fit.bpm)} BPM from ${Math.round(section.fit.offset)} ms`, bpm: section.fit.bpm, offset: Math.round(section.fit.offset) } : null,
                    });
                } else if (Math.abs(shift) >= shiftHintMs) {
                    const first = Math.round(segment.start + shift);
                    items.push({
                        warn: Math.abs(shift) >= shiftWarnMs,
                        text: clear
                            ? `The hits land ${Math.abs(shift).toFixed(0)} ms ${shift > 0 ? 'late' : 'early'} on the grid: the first beat is probably nearer ${first} ms.`
                            : `The hits land about ${Math.abs(shift).toFixed(0)} ms ${shift > 0 ? 'late' : 'early'} on the grid, but they're too scattered to say exactly: listen with the beat clicks.`,
                        fix: clear ? { label: `Try ${first} ms`, bpm: segment.bpm, offset: first } : null,
                    });
                }
                if (!clear && !worth)
                    items.push({ text: `The strong hits are scattered (±${section.spread.toFixed(0)} ms), so they can't pin the beat down to a few ms: trust your ears here.` });
            }
        } else {
            for (const section of sections) {
                const from = `section ${section.index + 1} (from ${clockText(section.segment.start).replace(/\.\d+$/, '')})`;
                if (section.shift !== undefined && Math.abs(section.shift) >= shiftHintMs)
                    items.push({
                        warn: Math.abs(section.shift) >= shiftWarnMs,
                        text: `In ${from}, the hits land ${Math.abs(section.shift).toFixed(0)} ms ${section.shift > 0 ? 'late' : 'early'} on the grid.`,
                    });
                if (section.offbeat !== undefined && section.offbeat >= offbeatRatio)
                    items.push({ warn: true, text: `In ${from}, the strongest hits fall between the beats more than on them: half a beat off?` });
                if (section.shift === undefined)
                    items.push({ text: `${from[0].toUpperCase()}${from.slice(1)}, at ${+section.segment.bpm.toFixed(2)} BPM, has too few clear hits to judge: listen to it with the beat clicks.` });
            }
        }
        if (onsets >= 50 && onGrid < 0.6)
            items.push({ warn: true, text: `Only ${Math.round(onGrid * 100)}% of the onsets sit on the grid: the tempo may be wrong, or the song changes tempo or is played freely.` });

        if (!trial) {
            // Tempo detection's usual mistake is half or double the tempo: say when it nearly chose one.
            const detected = report.segments[0].bpm;
            const rival = timing.bpmOverridden ? null : timing.candidates.slice(1).find((c) =>
                c.strength >= 0.85 && [2, 0.5, 1.5, 2 / 3].some((k) => Math.abs(c.bpm / (detected * k) - 1) < 0.02));
            if (rival)
                items.push({
                    text: `The tempo detection nearly chose ${bpmText(rival.bpm)} BPM: listen with the beat clicks.`,
                    fix: { label: `Try ${bpmText(rival.bpm)} BPM`, bpm: rival.bpm, offset: report.segments[0].start },
                });
            else if (!timing.bpmOverridden && timing.confidence < 0.5)
                items.push({ text: `The tempo detection wasn't sure (${Math.round(timing.confidence * 100)}%): listen with the beat clicks.` });
        }

        const warn = items.some((item) => item.warn);
        box.className = `verdict${warn ? ' warn' : ''}`;
        const headline = document.createElement('p');
        headline.className = 'headline';
        const subject = trial ? 'With this timing, the grid' : 'The timing';
        const scattered = sections.some((s) => s.spread > scatteredMs);
        headline.textContent = warn ? `${subject} may be off.` : scattered ? `${subject} looks about right.` : `${subject} looks right.`;
        box.append(headline);

        const spreads = sections.filter((s) => s.spread !== undefined);
        if (spreads.length) {
            const spread = Math.max(...spreads.map((s) => s.spread));
            const detail = document.createElement('p');
            detail.className = 'detail';
            detail.textContent = `The strong hits are steady to ±${spread.toFixed(0)} ms (half of them closer); ${Math.round(onGrid * 100)}% of the onsets are on the grid.`;
            box.append(detail);
        }
        if (items.length) {
            const list = document.createElement('ul');
            for (const item of items) {
                const li = document.createElement('li');
                li.className = item.warn ? 'warn' : 'info';
                li.append(item.text);
                if (item.fix) {
                    const chip = document.createElement('button');
                    chip.type = 'button';
                    chip.className = 'chip';
                    chip.textContent = item.fix.label;
                    chip.addEventListener('click', () => tryTiming(item.fix.bpm, item.fix.offset));
                    li.append(chip);
                }
                list.append(li);
            }
            box.append(list);
        }
    }

    // ---- trying another timing -------------------------------------------------------------------------------------

    // Timing set by hand is one tempo for the whole song (as the analysis takes it): the grid, the clicks, the snaps
    // and the verdict follow it at once, before analysing with it.
    function tryTiming(bpm, offset) {
        if (!report || !(bpm >= 20 && bpm <= 1000) || !Number.isFinite(offset))
            return renderTrial();
        bpm = Math.round(bpm * 1000) / 1000;
        offset = Math.round(offset * 100) / 100;
        const base = report.segments[0];
        const same = report.segments.length === 1 && Math.abs(bpm - base.bpm) < 1e-6 && Math.abs(offset - base.start) < 0.005;
        trial = same ? null : { bpm, offset, segments: timingOf([{ start: offset, bpm, meter: base.meter }]) };
        retimed();
    }

    // A map's own timing, all its timing points, as a trial.
    function tryMapTiming(map) {
        const first = map.segments[0];
        trial = { bpm: first.bpm, offset: first.start, segments: map.segments, map: map.label };
        retimed();
    }

    // Everything that follows the grid shown.
    function retimed() {
        snapAll();
        renderTrial();
        renderVerdict();
        renderMap();
        resetClicks();
        requestDraw();
    }

    // Timing set by hand is one tempo: a trial of several (a map's) can be looked at, not analysed with.
    const oneTempo = () => !trial || trial.segments.length === 1;

    const tried = () => trial ?? { bpm: report.segments[0].bpm, offset: report.segments[0].start };

    function renderTrial() {
        const current = tried();
        $('trial-bpm').value = bpmText(current.bpm);
        $('trial-offset').value = `${+current.offset.toFixed(2)}`;
        $('trial-bar').classList.toggle('trying', !!trial);
        $('trial-reset').hidden = !trial;
        $('trial-analyse').hidden = !trial;
        $('trial-analyse').disabled = !song || busy || !canAnalyse() || !oneTempo();
        $('trial-analyse').title = oneTempo() ? '' : 'Timing set by hand is one tempo for the whole song: this map has several timing points.';
        const note = $('trial-note');
        note.hidden = !trial;
        if (trial?.map)
            note.textContent = `Trying the timing of ${trial.map}${trial.segments.length > 1 ? ` (${trial.segments.length} timing points)` : ''}: the grid, the clicks and the bottom lane follow it, and the onsets are snapped to it here as your PC would.`
                + (oneTempo() ? ' Analyse with it to see exactly what the mapper gets.' : ' Timing set by hand is one tempo for the whole song, so it can be looked at here, not analysed or generated with.');
        else
            note.textContent = 'Trying this timing: the grid, the clicks and the bottom lane follow it, and the onsets are snapped to it here as your PC would. Analyse with it to see exactly what the mapper gets.'
                + (report.segments.length > 1 ? ` Timing set by hand is one tempo for the whole song, where the analysis found ${report.segments.length} sections.` : '');
        const request = report.request;
        $('to-generate').textContent = (trial && oneTempo()) || (!trial && (request.bpm !== undefined || request.offsetMs !== undefined))
            ? 'Generate with this timing →'
            : 'Generate a mapset from this song →';
    }

    for (const button of document.querySelectorAll('#trial-bar [data-bpm], #trial-bar [data-offset]')) {
        button.addEventListener('click', () => {
            const current = tried();
            tryTiming(current.bpm + Number(button.dataset.bpm || 0), current.offset + Number(button.dataset.offset || 0));
        });
    }
    $('trial-bpm').addEventListener('change', () => tryTiming(Number($('trial-bpm').value), tried().offset));
    $('trial-offset').addEventListener('change', () => tryTiming(tried().bpm, Number($('trial-offset').value)));
    $('trial-reset').addEventListener('click', () => {
        trial = null;
        retimed();
    });
    $('trial-analyse').addEventListener('click', () => {
        const current = tried();
        $('bpm').value = bpmText(current.bpm);
        $('offset').value = `${+current.offset.toFixed(2)}`;
        analyse();
    });

    // The generator page, with this song and the timing settled on here: a trial, or what this analysis was asked
    // for. Detected timing isn't passed on: the generator detects it the same way, sections and all.
    $('to-generate').addEventListener('click', async () => {
        const query = new URLSearchParams({ from: 'analysis' });
        const timing = trial ? (oneTempo() ? { bpm: trial.bpm, offsetMs: trial.offset } : {}) : report.request;
        if (timing.bpm !== undefined)
            query.set('bpm', bpmText(timing.bpm));
        if (timing.offsetMs !== undefined)
            query.set('offset', `${+timing.offsetMs.toFixed(2)}`);
        try {
            await window.taikoHandoff.put(song);
        } catch {
            // no IndexedDB here: the generator page asks for the song again
        }
        location.href = `/?${query}`;
    });

    // ---- analysed lately -----------------------------------------------------------------------------------------

    // The last five analyses are kept in this browser (recent.js), to open again after a reload without the PC.
    const recentId = (file) => `${file.name}|${file.size}`;

    async function remember(kept, raw) {
        if (typeof window.taikoRecent === 'undefined' || !kept.song)
            return;
        const line = {
            id: recentId(kept.song),
            at: Date.now(),
            name: kept.song.name,
            bpm: raw.timing.segments[0]?.bpm ?? null,
            sections: raw.timing.segments.length,
            maps: (raw.maps || []).length,
            durationMs: raw.durationMs,
        };
        try {
            await window.taikoRecent.put(line, {
                song: kept.song,
                request: kept.request,
                raw,
                mapNames: kept.mapNames,
                maps: kept.maps,
                mapsFrom: kept.mapsFrom,
            });
            $('recent-note').classList.remove('warn');
        } catch {
            $('recent-note').textContent = 'This browser wouldn\'t keep the last analysis (its storage is full or limited): it can\'t be opened again after a reload.';
            $('recent-note').classList.add('warn');
        }
        renderRecent();
    }

    function ago(at) {
        const minutes = Math.round((Date.now() - at) / 60000);
        if (minutes < 1) return 'just now';
        if (minutes < 60) return `${minutes} min ago`;
        if (minutes < 60 * 24) return `${Math.round(minutes / 60)} h ago`;
        return new Date(at).toLocaleDateString();
    }

    async function renderRecent() {
        const box = $('recent');
        let lines = [];
        try {
            lines = typeof window.taikoRecent === 'undefined' ? [] : await window.taikoRecent.list();
        } catch {
            lines = []; // no IndexedDB here (private browsing in some browsers): nothing kept
        }
        const list = $('recent-list');
        list.replaceChildren();
        box.hidden = !lines.length;
        for (const line of lines) {
            const li = document.createElement('li');
            const label = document.createElement('span');
            const bpm = line.bpm === null ? '' : ` · ${bpmText(line.bpm)} BPM${line.sections > 1 ? ` (+${line.sections - 1} more)` : ''}`;
            const length = line.durationMs ? ` · ${clockText(line.durationMs).replace(/\.\d+$/, '')}` : '';
            label.textContent = `${line.name}${bpm}${length}${line.maps ? ` · ${line.maps} map${line.maps === 1 ? '' : 's'}` : ''} · ${ago(line.at)}`;
            const openIt = document.createElement('button');
            openIt.type = 'button';
            openIt.className = 'small';
            openIt.textContent = 'Open';
            openIt.disabled = busy;
            openIt.addEventListener('click', () => openRecent(line));
            const forget = document.createElement('button');
            forget.type = 'button';
            forget.className = 'small secondary';
            forget.textContent = 'Forget';
            forget.addEventListener('click', async () => {
                try {
                    await window.taikoRecent.forget(line.id);
                } catch {
                    // already gone
                }
                renderRecent();
            });
            li.append(label, openIt, forget);
            list.append(li);
        }
    }

    async function openRecent(line) {
        if (busy)
            return;
        showError('');
        let entry = null;
        try {
            entry = await window.taikoRecent.get(line.id);
        } catch {
            entry = null;
        }
        if (!entry?.song || !entry.raw)
            return showError('That analysis is no longer kept in this browser.');
        waiting = false;
        setSong(entry.song);
        maps = entry.maps || [];
        mapsFrom = entry.mapsFrom ?? null;
        renderMaps();
        const request = entry.request || {};
        if (request.bpm !== undefined)
            $('bpm').value = bpmText(request.bpm);
        if (request.offsetMs !== undefined)
            $('offset').value = `${+request.offsetMs.toFixed(2)}`;
        if (request.bpm !== undefined || request.offsetMs !== undefined)
            $('timing').open = true;
        load(entry.raw, request, entry.mapNames || []);
        setStage(`Opened from this browser: analysed ${ago(line.at)}. Analyse again to have your PC look at it anew.`, 'ok');
    }

    renderRecent();

    // ---- a map to compare with -----------------------------------------------------------------------------------

    // The maps that came with the song were read on the PC by osu!'s own code: their timing, notes and star rating.
    let mapIndex = -1; // the one compared with (its index among those sent), or -1

    function prepareMap(m, name) {
        // What the PC's model thinks of each note (older agents: nothing), carried with it before sorting.
        const view = m.model ?? null;
        const notes = (m.notes || []).map((n, i) => ({
            time: n.timeMs, kat: n.kat, big: n.big,
            model: view?.hit?.[i] != null ? { hit: view.hit[i], colour: view.colour[i], size: view.size[i] } : null,
        })).sort((a, b) => a.time - b.time);
        const rolls = (m.rolls || []).map((r, i) => ({ start: r.startMs, end: r.endMs, swell: r.swell, big: r.big, model: view?.rolls?.[i] ?? null }))
            .sort((a, b) => a.start - b.start);
        return {
            index: m.index,
            name,
            problem: m.problem,
            label: m.problem ? name : `${m.version || name}${m.creator ? ` (${m.creator})` : ''}`,
            stars: m.starRating,
            audioFile: m.audioFile,
            segments: m.problem || !(m.timing || []).length ? [] : timingOf(m.timing.map((s) => ({ start: s.startMs, bpm: s.bpm, meter: s.beatsPerMeasure }))),
            notes,
            rolls,
            hits: [...notes.map((n) => n.time), ...rolls.map((r) => r.start)].sort((a, b) => a - b),
            model: view ? { name: view.model, style: view.style, expected: expectedTicks(view) } : null,
        };
    }

    // The ticks where the model put at least 2% on a note: { time, p } each, in order.
    function expectedTicks(view) {
        const times = bytes(view.expectedTimes || '');
        const levels = bytes(view.expectedLevels || '');
        const data = new DataView(times.buffer);
        const ticks = [];
        for (let i = 0; i < levels.length && (i + 1) * 4 <= times.length; i++)
            ticks.push({ time: data.getFloat32(i * 4, true), p: levels[i] / 255 });
        return ticks.sort((a, b) => a.time - b.time);
    }

    const usableMaps = () => report.maps.filter((m) => !m.problem && m.hits.length && m.segments.length);
    const currentMap = () => report?.maps.find((m) => m.index === mapIndex) ?? null;

    // The busiest map: the most to compare.
    function defaultMap() {
        const usable = usableMaps();
        return usable.length ? usable.reduce((best, m) => (m.hits.length > best.hits.length ? m : best)).index : -1;
    }

    // The map's beats, over the stretch it has notes in, against the nearest beat of `segments`: how far each is, how
    // many are within 20 ms (as timing-eval counts a map's beats on our grid), how many fall between the beats.
    function beatsAgainst(map, segments) {
        const from = map.hits[0];
        const to = map.hits[map.hits.length - 1];
        const deltas = [];
        map.segments.forEach((s, i) => {
            const a = Math.max(from, i === 0 ? -Infinity : s.start);
            const b = Math.min(to, i + 1 < map.segments.length ? map.segments[i + 1].start - 1e-6 : Infinity);
            for (let k = Math.ceil((a - s.start) / s.beat - 1e-9); s.start + k * s.beat <= b; k++) {
                const t = s.start + k * s.beat;
                const ours = segments[segmentIndexAt(t, segments)];
                deltas.push({ d: t - (ours.start + Math.round((t - ours.start) / ours.beat) * ours.beat), beat: ours.beat });
            }
        });
        if (!deltas.length)
            return null;
        const near = deltas.filter((x) => Math.abs(x.d) <= x.beat / 4).map((x) => x.d).sort((a, b) => a - b);
        return {
            count: deltas.length,
            within: deltas.filter((x) => Math.abs(x.d) <= 20).length / deltas.length,
            between: deltas.filter((x) => Math.abs(x.d) > (x.beat * 3) / 8).length / deltas.length,
            median: near.length ? near[near.length >> 1] : null,
        };
    }

    // The map's notes (and roll starts) against the onsets heard nearest them: how many have one within 25 ms, and how
    // late the onsets are heard against the notes (osu!'s timeline against the analysis's).
    const matchMs = 25;
    function notesAgainstOnsets(map) {
        const onsets = report.byTime;
        const diffs = [];
        for (const t of map.hits) {
            const i = firstFrom(onsets, t, 'time');
            let best = null;
            for (const o of [onsets[i - 1], onsets[i]])
                if (o && (best === null || Math.abs(o.time - t) < Math.abs(best)))
                    best = o.time - t;
            if (best !== null && Math.abs(best) <= matchMs)
                diffs.push(best);
        }
        diffs.sort((a, b) => a - b);
        return { count: map.hits.length, matched: diffs.length / map.hits.length, median: diffs.length ? diffs[diffs.length >> 1] : null };
    }

    const tempoRatios = [[2, 'double'], [0.5, 'half'], [1.5, '1.5 times'], [2 / 3, 'two thirds of'], [4 / 3, 'four thirds of'], [0.75, 'three quarters of'], [3, 'three times'], [1 / 3, 'a third of']];
    const percent = (share) => `${Math.round(share * 100)}%`;

    function renderMap() {
        const box = $('map-box');
        box.replaceChildren();
        const usable = report ? usableMaps() : [];
        const unread = report ? report.maps.filter((m) => m.problem || !m.hits.length) : [];
        box.hidden = !report || !report.maps.length;
        if (box.hidden)
            return;
        const items = []; // { warn, text, fix }
        const map = currentMap();

        const head = document.createElement('div');
        head.className = 'maphead';
        if (map) {
            head.append('Compared with ');
            const select = document.createElement('select');
            select.id = 'map-select';
            select.setAttribute('aria-label', 'The map compared with');
            for (const m of usable) {
                const option = document.createElement('option');
                option.value = String(m.index);
                option.textContent = `${m.label} · ${m.stars.toFixed(2)}★ · ${m.hits.length} notes`;
                option.selected = m.index === mapIndex;
                select.append(option);
            }
            select.addEventListener('change', () => {
                mapIndex = Number(select.value);
                if (trial?.map)
                    trial = null;
                layout();
                retimed();
            });
            head.append(select);
            const tryIt = document.createElement('button');
            tryIt.type = 'button';
            tryIt.className = 'chip';
            tryIt.textContent = 'Try its timing';
            tryIt.disabled = trial?.map === map.label;
            tryIt.addEventListener('click', () => tryMapTiming(map));
            head.append(tryIt);
        } else {
            head.append('None of the maps sent could be compared.');
        }
        const stop = document.createElement('button');
        stop.type = 'button';
        stop.className = 'link';
        stop.textContent = 'Stop comparing';
        stop.addEventListener('click', () => {
            if (trial?.map)
                trial = null;
            report.maps = [];
            mapIndex = -1;
            maps = [];
            mapsFrom = null;
            renderMaps();
            layout();
            retimed();
        });
        head.append(stop);
        box.append(head);

        if (map) {
            const tempos = map.segments.map((s) => `${+s.bpm.toFixed(2)}`).filter((t, i, all) => i === 0 || t !== all[i - 1]);
            items.push({ text: map.segments.length === 1
                ? `Its timing: ${tempos[0]} BPM from ${+map.segments[0].start.toFixed(2)} ms.`
                : `Its timing: ${map.segments.length} timing points (${tempos.join(' → ')} BPM), from ${+map.segments[0].start.toFixed(2)} ms.` });

            if (trial?.map === map.label) {
                items.push({ text: 'You are trying its timing: the verdict above and the bottom lane read the onsets against it.' });
            } else {
                const segments = grid();
                const ours = trial ? 'the timing you are trying' : 'our grid';
                const theirs = map.segments[segmentIndexAt(map.hits[0], map.segments)];
                const mine = segments[segmentIndexAt(map.hits[0], segments)];
                const ratio = mine.bpm / theirs.bpm;
                const beats = beatsAgainst(map, segments);
                const within = beats ? `${percent(beats.within)} of its beats are within 20 ms of a beat of ${ours}` : '';
                if (Math.abs(ratio - 1) < 0.001) {
                    const late = beats?.median ?? 0;
                    items.push({
                        warn: beats && beats.within < 0.8,
                        text: `It has the tempo of ${ours}; its beats are ${Math.abs(late) < 0.5 ? 'on' : `${Math.abs(late).toFixed(0)} ms ${late > 0 ? 'later than' : 'earlier than'}`} ${trial ? 'those' : 'ours'} (median): ${within}.`,
                    });
                    if (beats && beats.between >= 0.5)
                        items.push({ warn: true, text: `Most of its beats fall between ${trial ? 'those of the timing tried' : 'ours'}: one of the two grids is half a beat off.` });
                } else if (Math.abs(ratio - 1) < 0.05) {
                    items.push({ warn: true, text: `Its tempo is ${bpmText(theirs.bpm)} BPM, ${ours} ${bpmText(mine.bpm)}: ${within}.` });
                } else {
                    const named = tempoRatios.find(([r]) => Math.abs(ratio / r - 1) < 0.01);
                    items.push({
                        warn: true,
                        text: named
                            ? `The tempo of ${ours} is ${named[1]} its tempo (${bpmText(mine.bpm)} against ${bpmText(theirs.bpm)} BPM): ${within}.`
                            : `Its tempo (${bpmText(theirs.bpm)} BPM) and that of ${ours} (${bpmText(mine.bpm)} BPM, where its notes start) don't match${within ? `: ${within}` : ''}.`,
                    });
                }
            }

            const notes = notesAgainstOnsets(map);
            items.push(notes.median === null
                ? { warn: true, text: `None of its ${notes.count} notes has an onset within ${matchMs} ms of it: is it a map of this song?` }
                : {
                    warn: notes.matched < 0.5,
                    text: `${percent(notes.matched)} of its ${notes.count} notes have an onset within ${matchMs} ms; those onsets are heard ${Math.abs(notes.median) < 0.5 ? 'right on' : `${Math.abs(notes.median).toFixed(0)} ms ${notes.median > 0 ? 'after' : 'before'}`} the notes (median).`,
                });
            if (map.model)
                items.push(...modelItems(map));
            if (map.audioFile && song && map.audioFile.toLowerCase() !== song.name.toLowerCase())
                items.push({ text: `It plays “${map.audioFile}”, and the song analysed is “${song.name}”: if that's another file, its timing may not fit this one.` });
        }
        if (unread.length) {
            const shown = unread.slice(0, 3).map((m) => `${m.name}: ${m.problem || 'it has no notes.'}`);
            items.push({ text: `${unread.length === 1 ? 'One map' : `${unread.length} maps`} couldn't be compared. ${shown.join(' ')}${unread.length > 3 ? ' …' : ''}` });
        }

        const list = document.createElement('ul');
        for (const item of items) {
            const li = document.createElement('li');
            li.className = item.warn ? 'warn' : 'info';
            li.textContent = item.text;
            list.append(li);
        }
        box.append(list);
        if (map?.model)
            box.append(modelMoments(map));
    }

    // ---- what the model thinks of the map ------------------------------------------------------------------------

    // The PC's model read the map tick by tick, as it read the maps it learned from: at each tick, given the song and
    // the map up to there, how likely a note was. A likely note is one it would have placed; an unlikely one is
    // something it doesn't hear or doesn't expect.
    const chance = (p) => (p < 0.005 ? '<1%' : `${Math.round(p * 100)}%`); // sent to three decimals: 0 is under 0.05%
    const mean = (list) => list.reduce((sum, v) => sum + v, 0) / list.length;
    const scored = (map) => map.notes.filter((n) => n.model);

    // The note's divisor against the map's own beats (1 for a beat, 2 for a half beat…), or 0 off all of them.
    function divisorOf(map, t) {
        const s = map.segments[segmentIndexAt(t, map.segments)];
        const beats = (t - s.start) / s.beat;
        return divisors.find((d) => (Math.abs(beats * d - Math.round(beats * d)) * s.beat) / d <= 2) ?? 0;
    }

    // Was an onset heard within 25 ms of `t`?
    function heard(t) {
        const onsets = report.byTime;
        const i = firstFrom(onsets, t, 'time');
        return [onsets[i - 1], onsets[i]].some((o) => o && Math.abs(o.time - t) <= matchMs);
    }

    // Is there a note or roll start of the map within `withinMs` of `t`?
    function mapHitNear(map, t, withinMs) {
        let lo = 0;
        let hi = map.hits.length;
        while (lo < hi) {
            const mid = (lo + hi) >> 1;
            if (map.hits[mid] < t - withinMs) lo = mid + 1; else hi = mid;
        }
        return lo < map.hits.length && map.hits[lo] <= t + withinMs;
    }

    // Where the model was at least even on a note and the map has none near: the peaks of its curve, likeliest first.
    function missedByMap(map) {
        if (map.model.missed)
            return map.model.missed;
        const ticks = map.model.expected;
        const near = 40;
        const inRoll = (t) => map.rolls.some((r) => t >= r.start - near && t <= r.end + near);
        const peaks = [];
        for (let i = 0; i < ticks.length; i++) {
            const k = ticks[i];
            if (k.p < 0.5)
                continue;
            let top = true;
            for (let j = i - 1; top && j >= 0 && ticks[j].time >= k.time - near; j--)
                top = ticks[j].p <= k.p;
            for (let j = i + 1; top && j < ticks.length && ticks[j].time <= k.time + near; j++)
                top = ticks[j].p < k.p;
            if (top && !mapHitNear(map, k.time, near) && !inRoll(k.time))
                peaks.push(k);
        }
        return (map.model.missed = peaks.sort((a, b) => b.p - a.p));
    }

    function modelItems(map) {
        const notes = scored(map);
        if (!notes.length)
            return [];
        const items = [];
        const share = (test) => percent(notes.filter(test).length / notes.length);
        const style = map.model.style ? `in ${map.model.style}'s learned style` : 'in the generic style (it never learned this mapper)';
        items.push({
            text: `The model (${map.model.name}, ${style}) read the map note by note: it gave its notes ${chance(mean(notes.map((n) => n.model.hit)))} on average, `
                + `and ${share((n) => n.model.hit >= 0.5)} of them even odds or better. Given a note, it agreed on the colour of ${share((n) => n.model.colour >= 0.5)} `
                + `and the size of ${share((n) => n.model.size >= 0.5)}.`,
        });

        const byDivisor = [1, 2, 4, 8, 16, 3, 6, 12, 0]
            .map((d) => ({ d, list: notes.filter((n) => divisorOf(map, n.time) === d) }))
            .filter((x) => x.list.length >= 5)
            .map((x) => `${x.d ? divisorName[x.d] : 'off the beat'} ${chance(mean(x.list.map((n) => n.model.hit)))} (${x.list.length})`);
        if (byDivisor.length > 1)
            items.push({ text: `By rhythm, against its own beats: ${byDivisor.join(' · ')}.` });

        const withOnset = notes.filter((n) => heard(n.time));
        const without = notes.filter((n) => !heard(n.time));
        if (withOnset.length && without.length) {
            const a = mean(withOnset.map((n) => n.model.hit));
            const b = mean(without.map((n) => n.model.hit));
            items.push({
                warn: b < 0.5 * a,
                text: `Notes with an onset heard within ${matchMs} ms: ${chance(a)} on average (${withOnset.length}); without one: ${chance(b)} (${without.length})`
                    + (b < 0.5 * a ? ': what the analysis doesn\'t hear, the model mostly doesn\'t place.' : '.'),
            });
        }

        const missed = missedByMap(map);
        if (missed.length)
            items.push({ text: `It expected a note (even odds or better) at ${missed.length} ${missed.length === 1 ? 'place' : 'places'} where the map has none.` });
        return items;
    }

    // Chips that jump to its least expected notes, and to where it expected a note the map doesn't have.
    function modelMoments(map) {
        const box = document.createElement('div');
        box.className = 'moments';
        const row = (title, moments) => {
            if (!moments.length)
                return;
            const line = document.createElement('p');
            line.append(title);
            for (const m of moments) {
                const chip = document.createElement('button');
                chip.type = 'button';
                chip.className = 'chip';
                chip.textContent = `${clockText(m.time)} ${m.what} ${chance(m.p)}`;
                chip.addEventListener('click', () => showAt(m.time));
                line.append(' ', chip);
            }
            box.append(line);
        };
        row('Its least expected notes:', [...scored(map)].sort((a, b) => a.model.hit - b.model.hit).slice(0, 6)
            .map((n) => ({ time: n.time, what: `${n.big ? 'big ' : ''}${n.kat ? 'kat' : 'don'}`, p: n.model.hit })));
        row('Where it expected a note the map hasn\'t:', missedByMap(map).slice(0, 6).map((k) => ({ time: k.time, what: 'none', p: k.p })));
        return box;
    }

    // Zooms in on a moment (to a few beats) and puts the playhead there.
    function showAt(ms) {
        follow.checked = false;
        view.span = Math.min(view.span, 4000);
        view.start = ms - view.span / 2;
        clampView();
        seek(ms);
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
        const box = fact('Try another tempo', null, 'Puts the grid at that tempo, from the same first beat.');
        for (const tempo of tempos) {
            const chip = document.createElement('button');
            chip.type = 'button';
            chip.className = 'chip';
            chip.textContent = tempo.label;
            chip.addEventListener('click', () => {
                tryTiming(tempo.bpm, report.segments[0].start);
                $('verdict').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
            });
            box.append(chip);
        }
        facts.append(box);

        const analysed = report.onsets.map((o) => o.analysed);
        const onTick = analysed.filter((o) => o.onTick);
        const meanResidual = onTick.length ? onTick.reduce((sum, o) => sum + Math.abs(o.residual), 0) / onTick.length : 0;
        facts.append(fact('Onsets', `${analysed.length}`,
            `${analysed.length ? Math.round(onTick.length / analysed.length * 100) : 0}% on the grid, ${meanResidual.toFixed(1)} ms from their tick on average`
            + (report.peaks ? `; peaks over the orange bar, at least ${+report.peaks.separation.toFixed(1)} ms apart` : '')));

        const snaps = fact('Where they snapped', null, null);
        const table = document.createElement('div');
        table.className = 'snaps';
        const counts = [1, 2, 4, 8, 16, 3, 6, 12].map((d) => ({ label: divisorName[d], color: `var(--snap-${d})`, count: onTick.filter((o) => o.divisor === d).length }));
        counts.push({ label: 'off', color: 'var(--off)', count: analysed.length - onTick.length });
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

    // The analysis's timing sections, when it found several: where each starts, its tempo, and how its onsets sit.
    // What timing detection weighed, region by region: the tempo found, refined and used; where the beat fold put the
    // beat and how the half-beat vote went.
    function renderInternals() {
        const box = $('internals');
        box.replaceChildren();
        const data = report?.internals;
        box.hidden = !showingInternals();
        if (box.hidden)
            return;
        const title = document.createElement('h3');
        title.textContent = 'Timing internals: what detection weighed (click a region to go there)';
        const summary = document.createElement('p');
        summary.className = 'hint';
        const tolerance = data.regions[0]?.driftToleranceMs;
        summary.textContent = data.tempoWindows.length
            ? `Tempo found in ${data.tempoWindows.length} windows of 8 s, every 4 s: ${data.regionsFound.length} region${data.regionsFound.length === 1 ? '' : 's'}, `
                + `${data.regions.length} after merging those another region's tempo explains as well. Each region's tempo is refined from how its beat's phase slides `
                + '(the slope in the lane), and taken as a whole number within 0.3 BPM.'
            : `A BPM was given by hand, so no tempo was detected: the beat's phase is tracked in 8 s windows, every 2 s, and a new segment starts where it drifts past ±${tolerance ?? '?'} ms.`;
        const table = document.createElement('table');
        table.innerHTML = '<thead><tr><th>Region</th><th>From</th><th>Tempo</th><th>Beat folds at</th><th>Half-beat vote: bands 1–4 · first onset · sections</th><th>Total</th><th>First beat</th></tr></thead>';
        const body = document.createElement('tbody');
        const signed = (v) => `${v > 0 ? '+' : v < 0 ? '−' : ''}${Math.abs(v).toFixed(2)}`;
        data.regions.forEach((r, i) => {
            const vote = r.bandVotes.reduce((a, b) => a + b, 0) + r.firstOnsetVote + r.sectionStartVote;
            const tempo = [`${+r.estimatedBpm.toFixed(2)} found`];
            if (r.refinedBpm !== null && r.refinedBpm !== undefined)
                tempo.push(`${+r.refinedBpm.toFixed(2)} refined`);
            if (Math.abs(r.bpm - (r.refinedBpm ?? r.estimatedBpm)) > 1e-6)
                tempo.push(`${+r.bpm.toFixed(2)} used`);
            const cells = [
                `${i + 1}`,
                clockText(r.startMs),
                tempo.join(' → '),
                `${+r.foldOffsetMs.toFixed(1)} ms`,
                r.bandVotes.length ? `${r.bandVotes.map(signed).join(' ')} · ${signed(r.firstOnsetVote)} · ${signed(r.sectionStartVote)}` : 'no bands to vote',
                r.bandVotes.length ? `${signed(vote)}: ${r.halfBeatShifted ? 'moved half a beat' : 'kept'}` : 'kept',
                `${+r.offsetMs.toFixed(1)} ms`,
            ];
            const row = document.createElement('tr');
            for (const text of cells) {
                const cell = document.createElement('td');
                cell.textContent = text;
                row.append(cell);
            }
            if (r.bandVotes.length && Math.abs(vote) < 0.5)
                row.children[5].className = 'warn'; // a close call
            row.addEventListener('click', () => {
                view.start = r.startMs - view.span * 0.1;
                clampView();
                seek(Math.max(0, r.startMs));
            });
            body.append(row);
        });
        table.append(body);
        const note = document.createElement('p');
        note.className = 'hint';
        note.textContent = 'Folding the flux into one beat finds where the beat repeats, but it can lock onto the off-beat. Then each band votes the log of its attacks half a beat away over those here (positive: the other half), '
            + 'and the song\'s first strong onset and its biggest rises in loudness vote for the half they fall on; a positive total moves the beat half a beat. A total near 0 was a close call.';
        box.append(title, summary, table, note);
    }

    function renderSections() {
        const box = $('sections');
        box.replaceChildren();
        box.hidden = report.segments.length < 2;
        if (box.hidden)
            return;
        const title = document.createElement('h3');
        title.textContent = 'Timing sections (click one to go there)';
        const table = document.createElement('table');
        table.innerHTML = '<thead><tr><th>Section</th><th>Starts</th><th>Bar</th><th>BPM</th><th>Beats a bar</th><th>Onsets</th><th>On the grid</th><th>Strong hits land</th><th></th></tr></thead>';
        const body = document.createElement('tbody');
        for (const section of measure()) {
            const s = section.segment;
            const row = document.createElement('tr');
            const cells = [
                `${section.index + 1}`,
                clockText(s.start),
                `${s.barBase + 1}`,
                `${+s.bpm.toFixed(3)}`,
                `${s.meter}`,
                `${section.onsets}`,
                section.onsets ? `${Math.round(section.onTick / section.onsets * 100)}%` : '—',
                section.shift === undefined ? 'too few to tell' : section.shift === 0 ? 'on time' : `${signedMs(section.shift)} (${section.shift > 0 ? 'late' : 'early'})`,
            ];
            for (const text of cells) {
                const cell = document.createElement('td');
                cell.textContent = text;
                row.append(cell);
            }
            if (section.shift !== undefined && Math.abs(section.shift) >= shiftHintMs)
                row.lastChild.className = 'warn';
            // This section's tempo and beat for the whole song (from its first beat after the song's start), as a trial.
            const whole = document.createElement('td');
            const chip = document.createElement('button');
            chip.type = 'button';
            chip.className = 'chip';
            chip.textContent = 'Try for the whole song';
            chip.addEventListener('click', (event) => {
                event.stopPropagation();
                tryTiming(s.bpm, s.start - Math.floor(s.start / s.beat) * s.beat);
                $('verdict').scrollIntoView({ behavior: 'smooth', block: 'nearest' });
            });
            whole.append(chip);
            row.append(whole);
            row.addEventListener('click', () => {
                follow.checked = false;
                view.start = s.start - view.span * 0.1;
                clampView();
                seek(s.start);
            });
            body.append(row);
        }
        table.append(body);
        box.append(title, table);
    }

    // ---- drawing -------------------------------------------------------------------------------------------------

    const view = { start: 0, span: 10000 };
    const overview = $('overview');
    const timeline = $('timeline');
    let colors = {};
    let overviewImage = null; // the whole song's heat strip, redrawn on resize
    let hover = null;         // the time under the pointer, or null
    let hoverLane = null;     // the lane under it
    let drawQueued = false;

    function readColors() {
        const style = getComputedStyle(document.documentElement);
        const get = (name) => style.getPropertyValue(name).trim();
        colors = {
            text: get('--text'), muted: get('--muted'), border: get('--border'), card: get('--card'), input: get('--input'),
            curve: get('--curve'), off: get('--off'), accent: get('--accent'), kat: get('--accent-2'), warn: get('--warn'),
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
        if (loop) {
            g.globalAlpha = looping ? 0.25 : 0.12;
            g.fillStyle = colors.kat;
            g.fillRect(x(loop.start), 0, Math.max(2, x(loop.end) - x(loop.start)), h);
        }
        g.strokeStyle = colors.muted;
        g.globalAlpha = 0.8;
        for (const segment of grid().slice(1)) {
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

    // Lanes of the timeline, top to bottom ([top, bottom] each), laid out for what there is to show.
    let lanes = {};
    let fine = [0, 0]; // where the beat's subdivisions are drawn: down through the lanes of single hits
    const laneSizes = { ruler: 20, waveform: 56, spectrum: 100, strength: 90, onsets: 84, map: 60, model: 64, timing: 112, internals: 130 };
    const showingInternals = () => report?.internals?.regions?.length && $('show-internals').checked;

    function layout() {
        const wave = report?.waveform && $('show-wave').checked;
        const order = ['ruler', ...(wave ? ['waveform'] : []), 'spectrum', 'strength', 'onsets', ...(currentMap() ? ['map'] : []),
            ...(currentMap()?.model ? ['model'] : []), 'timing',
            ...(showingInternals() ? ['internals'] : [])];
        $('internals-toggle').hidden = !report?.internals?.regions?.length;
        if (report)
            renderInternals();
        $('map-mix').hidden = !currentMap();
        $('wave-toggle').hidden = !report?.waveform;
        lanes = {};
        let y = 0;
        for (const name of order) {
            lanes[name] = [y, y + laneSizes[name]];
            y += laneSizes[name] + (name === 'ruler' ? 2 : 4);
        }
        fine = [(lanes.waveform || lanes.spectrum)[0], (lanes.model || lanes.map || lanes.onsets)[1]];
        timeline.style.height = `${y}px`;
        requestDraw();
    }
    layout();

    function drawTimeline() {
        const { g, w, h } = fit(timeline);
        g.clearRect(0, 0, w, h);
        const pps = w / view.span;
        const x = (ms) => (ms - view.start) * pps;

        drawSpectrum(g, w, pps);
        drawGrid(g, w, h, pps, x);
        drawWaveform(g, w, pps);
        drawStrength(g, w, pps);
        drawOnsets(g, w, pps, x);
        drawMap(g, w, pps, x);
        drawModel(g, w, pps, x);
        drawTiming(g, w, x);
        drawInternals(g, w, x);

        if (loop) {
            const a = x(loop.start);
            const b = x(loop.end);
            g.fillStyle = colors.kat;
            g.globalAlpha = looping ? 0.09 : 0.045;
            g.fillRect(a, 0, b - a, h);
            g.globalAlpha = looping ? 0.9 : 0.45;
            g.fillRect(a, 0, b - a, 3);
            g.fillRect(a - 1, 0, 2, h);
            g.fillRect(b - 1, 0, 2, h);
            g.globalAlpha = 1;
        }

        // lane names
        g.font = '11px system-ui, sans-serif';
        const names = [
            ...(lanes.waveform ? [['waveform', lanes.waveform]] : []),
            ['spectrum (low → high)', lanes.spectrum],
            [report.peaks ? 'onset strength — an onset is a peak over the orange bar' : 'onset strength', lanes.strength],
            ['onsets, on their tick', lanes.onsets],
            ...(lanes.map ? [[`map: ${currentMap().label} — its notes, and its own beats in orange`, lanes.map]] : []),
            ...(lanes.model ? [['model: how likely a note was on each tick — red and blue at the map\'s notes, grey where it has none (line: even odds)', lanes.model]] : []),
            ['timing: onsets against the quarter beats (late ↑ early ↓)', lanes.timing],
            ...(lanes.internals ? [[report.internals.tempoWindows.length
                ? 'internals: tempo per 8 s window (dots as found, blue snapped), regions (orange found, white used) · beat phase per window and its slope'
                : 'internals: the beat\'s drift per window against the last anchor, and where it re-anchored', lanes.internals]] : []),
        ];
        for (const [name, [top]] of names) {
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
            g.fillRect(x(hover) - 0.5, fine[0], 1, h - fine[0]);
            g.globalAlpha = 1;
        }
    }

    // The song as the PC decoded it: each column from its lowest to its highest sample, so a hit's attack can be
    // seen against the beat lines; zoomed in past its 5 ms frames, an outline through them.
    function drawWaveform(g, w, pps) {
        const wave = report.waveform;
        if (!wave || !lanes.waveform)
            return;
        const [top, bottom] = lanes.waveform;
        const mid = (top + bottom) / 2;
        const half = (bottom - top) / 2 - 2;
        const y = (v) => mid - ((v - 128) / 127) * half;
        const values = wave.values;
        const frames = values.length / 2;
        const frameMs = 1000 / wave.rate;
        g.globalAlpha = 0.6;
        g.fillStyle = colors.text;
        if (frameMs * pps >= 1.5) {
            const f0 = Math.max(0, Math.floor(view.start / frameMs) - 1);
            const f1 = Math.min(frames - 1, Math.ceil((view.start + view.span) / frameMs) + 1);
            g.beginPath();
            for (let f = f0; f <= f1; f++)
                g.lineTo((f * frameMs - view.start) * pps, y(values[2 * f + 1]));
            for (let f = f1; f >= f0; f--)
                g.lineTo((f * frameMs - view.start) * pps, y(values[2 * f]));
            g.closePath();
            g.fill();
        } else {
            for (let c = 0; c < w; c++) {
                const f0 = Math.max(0, Math.floor((view.start + c / pps) / frameMs));
                const f1 = Math.min(frames - 1, Math.floor((view.start + (c + 1) / pps) / frameMs));
                if (f1 < f0)
                    continue;
                let low = 255;
                let high = 0;
                for (let f = f0; f <= f1; f++) {
                    low = Math.min(low, values[2 * f]);
                    high = Math.max(high, values[2 * f + 1]);
                }
                g.fillRect(c, y(high), 1, Math.max(1, y(low) - y(high)));
            }
        }
        g.globalAlpha = 1;
    }

    // What timing detection weighed: above, the tempo of each 8 s window (as found, then snapped to the song's tempo
    // where it's a simple ratio of it) and the regions it split the song into (found, and used after merging);
    // below, each window's beat phase — the slope that refined a region's tempo, or with a BPM given by hand the drift
    // against the last anchor, its tolerance and the re-anchors.
    function drawInternals(g, w, x) {
        if (!lanes.internals)
            return;
        const data = report.internals;
        const [top, bottom] = lanes.internals;
        const split = top + 22 + (bottom - top - 22) * 0.55;
        const end = view.start + view.span;
        g.globalAlpha = 0.05;
        g.fillStyle = colors.text;
        g.fillRect(0, top, w, bottom - top);
        g.globalAlpha = 1;
        segment(g, 0, split, w, split, colors.border, 1, 1);
        g.font = '10px system-ui, sans-serif';

        // tempo
        if (data.tempoWindows.length) {
            const used = data.regions.map((r) => r.bpm);
            const values = [...used, ...data.regionsFound.map((r) => r.bpm), ...data.tempoWindows.map((t) => t.snappedBpm)];
            const lo = Math.min(...values) * 0.9;
            const hi = Math.max(...values) * 1.1;
            const [y0, y1] = [top + 20, split - 4];
            const y = (bpm) => y1 - (Math.max(lo, Math.min(hi, bpm)) - lo) / (hi - lo) * (y1 - y0);
            for (const r of data.regionsFound) {
                if (r.endMs < view.start || r.startMs > end) continue;
                g.strokeStyle = colors.warn;
                g.lineWidth = 2;
                g.setLineDash([4, 3]);
                g.beginPath();
                g.moveTo(x(r.startMs), y(r.bpm));
                g.lineTo(x(r.endMs), y(r.bpm));
                g.stroke();
                g.setLineDash([]);
            }
            for (const r of data.regions) {
                if (r.endMs < view.start || r.startMs > end) continue;
                g.strokeStyle = colors.text;
                g.lineWidth = 2;
                g.beginPath();
                g.moveTo(x(r.startMs), y(r.bpm));
                g.lineTo(x(r.endMs), y(r.bpm));
                g.stroke();
                g.fillStyle = colors.text;
                g.fillText(`${+r.bpm.toFixed(2)}`, Math.max(2, x(r.startMs)) + 3, y(r.bpm) - 3);
            }
            g.beginPath();
            data.tempoWindows.forEach((t, i) => { if (i === 0) g.moveTo(x(t.centerMs), y(t.snappedBpm)); else g.lineTo(x(t.centerMs), y(t.snappedBpm)); });
            g.strokeStyle = colors.kat;
            g.lineWidth = 1.2;
            g.stroke();
            g.fillStyle = colors.muted;
            for (const t of data.tempoWindows) {
                if (t.centerMs < view.start - 4000 || t.centerMs > end + 4000) continue;
                const off = t.rawBpm < lo || t.rawBpm > hi;
                g.globalAlpha = off ? 0.45 : 0.9;
                g.beginPath();
                g.arc(x(t.centerMs), y(t.rawBpm), 2.2, 0, Math.PI * 2);
                g.fill();
            }
            g.globalAlpha = 1;
            g.fillStyle = colors.muted;
            g.fillText(`${+hi.toFixed(0)}`, w - 26, y0 + 8);
            g.fillText(`${+lo.toFixed(0)}`, w - 26, y1);
        }

        // phase
        const [p0, p1] = [split + 4, bottom - 4];
        const mid = (p0 + p1) / 2;
        for (const r of data.regions) {
            if (r.endMs < view.start || r.startMs > end) continue;
            if (r.drift.length) {
                const range = Math.max(10, r.driftToleranceMs * 1.3, ...r.drift.map((d) => Math.abs(d.driftMs)));
                const y = (ms) => mid - (ms / range) * (p1 - p0) / 2;
                for (const sign of [1, -1])
                    segment(g, x(r.startMs), y(sign * r.driftToleranceMs), x(r.endMs), y(sign * r.driftToleranceMs), colors.warn, 0.7, 1, true);
                g.beginPath();
                r.drift.forEach((d, i) => { if (i === 0) g.moveTo(x(d.timeMs), y(d.driftMs)); else g.lineTo(x(d.timeMs), y(d.driftMs)); });
                g.strokeStyle = colors.curve;
                g.lineWidth = 1.2;
                g.stroke();
                for (const d of r.drift.filter((d) => d.reanchored)) {
                    line(g, x(d.timeMs), p0, p1, colors.warn, 1, 2);
                    g.fillStyle = colors.warn;
                    g.fillText('re-anchor', x(d.timeMs) + 3, p0 + 9);
                }
            } else if (r.slope.length >= 3) {
                // the windows' phase and the straight line through them: its slope is how far the tempo was off
                const n = r.slope.length;
                const mx = r.slope.reduce((s, p) => s + p.timeMs, 0) / n;
                const my = r.slope.reduce((s, p) => s + p.phaseMs, 0) / n;
                const sxx = r.slope.reduce((s, p) => s + (p.timeMs - mx) ** 2, 0);
                const k = sxx > 0 ? r.slope.reduce((s, p) => s + (p.timeMs - mx) * (p.phaseMs - my), 0) / sxx : 0;
                const fit = (t) => my + k * (t - mx);
                const base = fit(r.slope[0].timeMs);
                const range = Math.max(10, ...r.slope.map((p) => Math.abs(p.phaseMs - base)), Math.abs(fit(r.slope[n - 1].timeMs) - base));
                const y = (ms) => mid - ((ms - base) / range) * (p1 - p0) / 2;
                segment(g, x(r.slope[0].timeMs), y(fit(r.slope[0].timeMs)), x(r.slope[n - 1].timeMs), y(fit(r.slope[n - 1].timeMs)), colors.warn, 0.9, 1.5);
                g.fillStyle = colors.curve;
                for (const p of r.slope) {
                    g.beginPath();
                    g.arc(x(p.timeMs), y(p.phaseMs), 2, 0, Math.PI * 2);
                    g.fill();
                }
                const perMinute = k * 60000;
                if (x(r.startMs) < w - 60) {
                    g.fillStyle = colors.muted;
                    g.fillText(`${perMinute >= 0 ? '+' : '−'}${Math.abs(perMinute).toFixed(1)} ms/min`, Math.max(2, x(r.startMs)) + 3, p1 - 2);
                }
            }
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
        const top = fine[0];
        const end = view.start + view.span;
        g.font = '11px system-ui, sans-serif';
        const segments = grid();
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
                            line(g, x(st), top, fine[1], colors.snap[d], d % 3 === 0 ? 0.55 : 0.45, 1, d % 3 === 0);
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

    // A line from (x0, y0) to (x1, y1).
    function segment(g, x0, y0, x1, y1, color, alpha, width, dashed = false) {
        g.globalAlpha = alpha;
        g.strokeStyle = color;
        g.lineWidth = width;
        if (dashed) g.setLineDash([3, 3]);
        g.beginPath();
        g.moveTo(x0, y0);
        g.lineTo(x1, y1);
        g.stroke();
        if (dashed) g.setLineDash([]);
        g.globalAlpha = 1;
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
        drawThreshold(g, w, pps, y, frameMs);
    }

    // The bar a peak must clear to be an onset (the local mean times a factor, as the PC picks them), in orange over
    // the strength: a peak under it wasn't taken. Zoomed out, each column shows the bar where its highest frame is.
    function drawThreshold(g, w, pps, y, frameMs) {
        const s = report.strength;
        const bar = report.peaks?.threshold;
        if (!bar)
            return;
        g.beginPath();
        if (frameMs * pps >= 1.5) {
            const f0 = Math.max(0, Math.floor((view.start - s.first) / frameMs) - 1);
            const f1 = Math.min(bar.length - 1, Math.ceil((view.start + view.span - s.first) / frameMs) + 1);
            for (let f = f0; f <= f1; f++) {
                const px = (s.first + f * frameMs - view.start) * pps;
                if (f === f0) g.moveTo(px, y(bar[f])); else g.lineTo(px, y(bar[f]));
            }
        } else {
            for (let c = 0; c <= w; c++) {
                const f0 = Math.max(0, Math.floor((view.start + c / pps - s.first) / frameMs));
                const f1 = Math.min(bar.length - 1, Math.floor((view.start + (c + 1) / pps - s.first) / frameMs));
                let top = f0;
                for (let f = f0; f <= f1; f++)
                    if (s.values[f] > s.values[top]) top = f;
                if (c === 0) g.moveTo(c, y(bar[top] ?? 0)); else g.lineTo(c, y(bar[top] ?? 0));
            }
        }
        g.globalAlpha = 0.9;
        g.strokeStyle = colors.warn;
        g.lineWidth = 1;
        g.stroke();
        g.globalAlpha = 1;
    }

    // The first onset in `list` at or after `ms`, by `key` (the list sorted by it).
    function firstFrom(list, ms, key) {
        let lo = 0;
        let hi = list.length;
        while (lo < hi) {
            const mid = (lo + hi) >> 1;
            if (list[mid][key] < ms) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    // The first onset drawn at or after `ms` (onsets are sorted by where they're drawn).
    const firstOnsetFrom = (ms) => firstFrom(report.onsets, ms, 'x');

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

    // Each onset's error against the quarter beats, and the strong ones' trend: flat on the middle line when the grid is
    // right, off it when the offset is, sloping when the tempo is. ±30 ms fills the lane (less when an eighth of a beat
    // is less), so a few ms read; what's further sits on the edge (eighth notes, triplets: not the beat's business).
    function drawTiming(g, w, x) {
        const [top, bottom] = lanes.timing;
        const middle = (top + bottom) / 2 + 6;
        const half = (bottom - top) / 2 - 10;
        const segments = grid();
        const range = Math.min(30, segments[segmentIndexAt(view.start + view.span / 2, segments)].beat / 8);
        const y = (ms) => middle - Math.max(-1, Math.min(1, ms / range)) * half;

        g.font = '10px system-ui, sans-serif';
        for (const ms of [-20, -10, 10, 20]) {
            if (Math.abs(ms) >= range)
                continue;
            g.globalAlpha = Math.abs(ms) === 10 ? 0.6 : 0.4;
            g.strokeStyle = colors.border;
            g.setLineDash([2, 4]);
            g.beginPath();
            g.moveTo(0, Math.round(y(ms)) + 0.5);
            g.lineTo(w, Math.round(y(ms)) + 0.5);
            g.stroke();
            g.setLineDash([]);
            g.globalAlpha = 0.9;
            g.fillStyle = colors.muted;
            g.fillText(signedMs(ms), w - 42, y(ms) + (ms > 0 ? -2 : 9));
        }
        g.globalAlpha = 0.7;
        g.fillStyle = colors.muted;
        g.fillRect(0, Math.round(middle), w, 1);

        const byTime = report.byTime;
        const from = firstFrom(byTime, view.start - 50, 'time');
        const to = firstFrom(byTime, view.start + view.span + 50, 'time');
        for (let i = from; i < to; i++) {
            const o = byTime[i];
            const strong = o.strength >= report.strongFrom;
            const strength = Math.min(1, o.strength);
            g.globalAlpha = strong ? 0.35 + 0.6 * strength : 0.22;
            g.fillStyle = o.onTick ? colors.snap[o.divisor] || colors.off : colors.off;
            g.beginPath();
            g.arc(x(o.time), y(o.err), strong ? 1.6 + 2.2 * Math.sqrt(strength) : 1.3, 0, Math.PI * 2);
            g.fill();
        }

        // the strong onsets' trend
        g.globalAlpha = 0.8;
        g.strokeStyle = colors.text;
        g.lineWidth = 1.75;
        g.beginPath();
        let drawing = false;
        for (const point of report.trend) {
            if (point.t < view.start - 2500 || point.t > view.start + view.span + 2500 || point.err === null) {
                drawing = false;
                continue;
            }
            if (drawing) g.lineTo(x(point.t), y(point.err));
            else g.moveTo(x(point.t), y(point.err));
            drawing = true;
        }
        g.stroke();
        g.globalAlpha = 1;
    }

    // The map compared with: its own bars (full height) and beats (the lane's foot), in orange over our grid's lines,
    // so a map timed apart from the analysis shows as two sets of lines apart.
    function drawMap(g, w, pps, x) {
        const map = currentMap();
        if (!map || !lanes.map)
            return;
        const [top, bottom] = lanes.map;
        g.globalAlpha = 0.07;
        g.fillStyle = colors.warn;
        g.fillRect(0, top, w, bottom - top);
        g.globalAlpha = 1;
        const end = view.start + view.span;
        g.font = '11px system-ui, sans-serif';
        map.segments.forEach((s, i) => {
            const from = Math.max(view.start, i === 0 ? -Infinity : s.start);
            const to = Math.min(end, i + 1 < map.segments.length ? map.segments[i + 1].start : Infinity);
            if (from >= to)
                return;
            const beatPx = s.beat * pps;
            let every = 1;
            while (beatPx * s.meter * every < 14) every *= 2;
            for (let b = Math.ceil((from - s.start) / s.beat - 1e-9); s.start + b * s.beat <= to; b++) {
                const t = s.start + b * s.beat;
                const inBar = ((b % s.meter) + s.meter) % s.meter;
                const bar = Math.floor(b / s.meter);
                if (inBar === 0 && ((bar % every) + every) % every === 0)
                    line(g, x(t), top, bottom, colors.warn, beatPx >= 10 ? 0.95 : 0.5, beatPx >= 10 ? 1.5 : 1);
                else if (inBar !== 0 && beatPx >= 6)
                    line(g, x(t), bottom - (bottom - top) * 0.3, bottom, colors.warn, 0.8, 1);
            }
            if (i > 0 && s.start >= view.start && s.start <= end) {
                g.fillStyle = colors.warn;
                g.fillText(`${+s.bpm.toFixed(2)} BPM`, x(s.start) + 4, bottom - 4);
            }
        });

        // Its notes as osu!taiko draws them: red dons, blue kats, the big ones bigger; drum rolls yellow, swells
        // orange, as bars over their length. Zoomed far out they thin to ticks.
        const mid = top + (bottom - top) * 0.42;
        const beat = map.segments[0].beat;
        const r = Math.max(1.5, Math.min(7, (beat * pps) / 5));
        for (const roll of map.rolls) {
            if (roll.end < view.start || roll.start > end)
                continue;
            const a = x(roll.start);
            const b = Math.max(a + 2, x(roll.end));
            const half = roll.big ? r * 1.4 : r;
            g.globalAlpha = 0.85;
            g.fillStyle = roll.swell ? colors.warn : '#e8b80e';
            g.fillRect(a, mid - half, b - a, half * 2);
            g.globalAlpha = 1;
        }
        const notes = map.notes;
        const slack = (8 * view.span) / Math.max(1, w);
        for (let i = firstFrom(notes, view.start - slack, 'time'); i < notes.length && notes[i].time <= end + slack; i++) {
            const n = notes[i];
            g.fillStyle = n.kat ? colors.kat : colors.accent;
            const radius = n.big ? r * 1.45 : r;
            if (radius <= 2) {
                g.fillRect(x(n.time) - 0.5, mid - radius * 2, 1, radius * 4);
                continue;
            }
            g.beginPath();
            g.arc(x(n.time), mid, radius, 0, Math.PI * 2);
            g.fill();
            if (radius >= 4) {
                g.strokeStyle = colors.card;
                g.lineWidth = 1;
                g.stroke();
            }
        }
    }

    // What the model thought, tick by tick: a bar as tall as the chance of a note there. At the map's notes the bar is
    // its colour, over a dot, so a note the model didn't expect is a dot with no bar; grey bars are ticks the map left
    // empty, so a tall one is a note the model expected and the author didn't place. Rolls in yellow, swells orange.
    function drawModel(g, w, pps, x) {
        const map = currentMap();
        if (!map?.model || !lanes.model)
            return;
        const [top, bottom] = lanes.model;
        const base = bottom - 5;
        const height = bottom - top - 22;
        const end = view.start + view.span;
        const slack = (8 * view.span) / Math.max(1, w);
        const bar = Math.max(1, Math.min(3, (map.segments[0].beat / 8) * pps));

        g.globalAlpha = 0.05;
        g.fillStyle = colors.kat;
        g.fillRect(0, top, w, bottom - top);
        g.globalAlpha = 1;
        segment(g, 0, base - height / 2, w, base - height / 2, colors.muted, 0.5, 1, true);

        const ticks = map.model.expected;
        g.fillStyle = colors.muted;
        g.globalAlpha = 0.6;
        for (let i = firstFrom(ticks, view.start - slack, 'time'); i < ticks.length && ticks[i].time <= end + slack; i++)
            g.fillRect(x(ticks[i].time) - bar / 2, base - ticks[i].p * height, bar, ticks[i].p * height);
        g.globalAlpha = 1;

        for (const roll of map.rolls) {
            if (roll.model === null || roll.start < view.start - slack || roll.start > end + slack)
                continue;
            g.fillStyle = roll.swell ? colors.warn : '#e8b80e';
            g.fillRect(x(roll.start) - bar, base - roll.model * height, bar * 2, roll.model * height);
        }
        const notes = map.notes;
        for (let i = firstFrom(notes, view.start - slack, 'time'); i < notes.length && notes[i].time <= end + slack; i++) {
            const n = notes[i];
            if (!n.model)
                continue;
            const at = x(n.time);
            g.fillStyle = n.kat ? colors.kat : colors.accent;
            g.fillRect(at - bar / 2 - 0.5, base - n.model.hit * height, bar + 1, n.model.hit * height);
            g.beginPath();
            g.arc(at, base + 1.5, Math.max(1.5, Math.min(3, bar)), 0, Math.PI * 2);
            g.fill();
        }
    }

    // The model's chance of a note on the tick nearest `ms`, within `withinMs`.
    function nearestExpected(ms, withinMs) {
        const ticks = currentMap()?.model?.expected;
        if (!ticks?.length)
            return null;
        const i = firstFrom(ticks, ms, 'time');
        let best = null;
        for (const k of [ticks[i - 1], ticks[i]])
            if (k && Math.abs(k.time - ms) <= withinMs && (best === null || Math.abs(k.time - ms) < Math.abs(best.time - ms)))
                best = k;
        return best;
    }

    function nearestMapNote(ms, withinMs) {
        const notes = currentMap()?.notes;
        if (!notes?.length)
            return null;
        const i = firstFrom(notes, ms, 'time');
        let best = null;
        for (const n of [notes[i - 1], notes[i]])
            if (n && Math.abs(n.time - ms) <= withinMs && (best === null || Math.abs(n.time - ms) < Math.abs(best.time - ms)))
                best = n;
        return best;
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

    function trendAt(ms) {
        const points = report.trend;
        if (!points.length)
            return null;
        const i = Math.round((ms - points[0].t) / 250);
        return points[i]?.err ?? null;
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
            if (hoverLane === 'internals') {
                const windows = report.internals.tempoWindows;
                const near = windows.reduce((best, w) => (best === null || Math.abs(w.centerMs - ms) < Math.abs(best.centerMs - ms) ? w : best), null);
                if (near && Math.abs(near.centerMs - ms) <= 2000)
                    parts.push(`tempo window at ${clockText(near.centerMs).replace(/\.\d+$/, '')}: ${+near.rawBpm.toFixed(2)} BPM found, ${+near.smoothedBpm.toFixed(2)} smoothed, ${+near.snappedBpm.toFixed(2)} snapped`);
            }
            if (hoverLane === 'strength') {
                const s = report.strength;
                const f = Math.round((ms - s.first) / (1000 / s.rate));
                if (f >= 0 && f < s.values.length) {
                    const level = (v) => `${Math.round((v / 255) * 100)}%`;
                    parts.push(`strength ${level(s.values[f])}${report.peaks ? `, the bar ${level(report.peaks.threshold[f])}` : ''}`);
                }
            }
            const note = nearestMapNote(ms, 8 * view.span / Math.max(1, timeline.clientWidth));
            if (note) {
                const heard = nearestOnset(note.time, matchMs);
                const gap = heard ? heard.time - note.time : null;
                parts.push(`map: ${note.big ? 'big ' : ''}${note.kat ? 'kat' : 'don'}${gap === null ? `, no onset within ${matchMs} ms` : `, an onset heard ${Math.abs(gap) < 0.5 ? 'right on it' : `${Math.abs(gap).toFixed(0)} ms ${gap > 0 ? 'after' : 'before'}`}`}`);
                if (note.model)
                    parts.push(`model: ${chance(note.model.hit)} a note here, ${chance(note.model.colour)} this colour, ${chance(note.model.size)} this size`);
            } else if (hoverLane === 'model') {
                const tick = nearestExpected(ms, 8 * view.span / Math.max(1, timeline.clientWidth));
                if (tick)
                    parts.push(`model: ${chance(tick.p)} a note here; the map has none`);
            }
            const local = trendAt(ms);
            if (local !== null)
                parts.push(`strong hits here: ${signedMs(local)}`);
        }
        return parts.join(' · ');
    }

    // ---- moving around -------------------------------------------------------------------------------------------

    const follow = $('follow');

    // The waveform lane can be put away; the choice is remembered by the browser.
    try {
        $('show-wave').checked = localStorage.getItem('taiko.waveform') !== 'off';
    } catch {
        // private browsing: shown
    }
    try {
        $('show-internals').checked = localStorage.getItem('taiko.internals') === 'on';
    } catch {
        // private browsing: hidden
    }
    $('show-internals').addEventListener('change', () => {
        try {
            localStorage.setItem('taiko.internals', $('show-internals').checked ? 'on' : 'off');
        } catch {
            // not remembered
        }
        layout();
        resize();
    });
    $('show-wave').addEventListener('change', () => {
        try {
            localStorage.setItem('taiko.waveform', $('show-wave').checked ? 'on' : 'off');
        } catch {
            // not remembered
        }
        layout();
        resize();
    });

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
    const onRuler = (event) => event.clientY - timeline.getBoundingClientRect().top <= lanes.ruler[1] + 2;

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

    // Dragging along the bar numbers picks a stretch to loop (on the beats, unless Alt is held); elsewhere it pans.
    let drag = null;
    timeline.addEventListener('pointerdown', (event) => {
        if (!report || event.button !== 0) return;
        timeline.focus();
        drag = { x: event.clientX, start: view.start, moved: false, picking: onRuler(event), from: timeAt(event, timeline) };
        timeline.setPointerCapture(event.pointerId);
    });
    timeline.addEventListener('pointermove', (event) => {
        if (!report) return;
        if (drag) {
            if (Math.abs(event.clientX - drag.x) > 3) {
                drag.moved = true;
                if (!drag.picking) {
                    timeline.classList.add('dragging');
                    follow.checked = false;
                }
            }
            if (drag.moved && drag.picking) {
                const a = onBeat(drag.from, event.altKey);
                const b = onBeat(timeAt(event, timeline), event.altKey);
                loop = { start: Math.max(0, Math.min(a, b)), end: Math.min(report.duration, Math.max(a, b)) };
            } else if (drag.moved) {
                view.start = drag.start - ((event.clientX - drag.x) / timeline.clientWidth) * view.span;
                clampView();
            }
        }
        timeline.style.cursor = !drag && onRuler(event) ? 'col-resize' : '';
        hover = timeAt(event, timeline);
        const y = event.clientY - timeline.getBoundingClientRect().top;
        hoverLane = Object.keys(lanes).find((name) => y >= lanes[name][0] && y <= lanes[name][1]) ?? null;
        requestDraw();
    });
    timeline.addEventListener('pointerup', (event) => {
        if (drag && !drag.moved)
            seek(timeAt(event, timeline));
        else if (drag?.picking && loop) {
            if (loop.end - loop.start >= 50) setLooping(true);
            else { loop = null; setLooping(false); }
        }
        drag = null;
        timeline.classList.remove('dragging');
    });
    timeline.addEventListener('pointerleave', () => { hover = null; hoverLane = null; requestDraw(); });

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
        const segments = grid();
        const segment = segments[segmentIndexAt(now(), segments)];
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
            case 'l': case 'L': toggleLoop(); break;
            case 'Escape': if (!loop) return; loop = null; setLooping(false); break;
            case 'Home': seek(looping ? loop.start : 0); break;
            default: return;
        }
        event.preventDefault();
    });

    // ---- looping -------------------------------------------------------------------------------------------------

    let loop = null;      // the stretch picked: { start, end } (ms), or null
    let looping = false;  // playing it over and over

    // The nearest beat of the grid shown, or `ms` itself when `free`.
    function onBeat(ms, free) {
        if (free)
            return ms;
        const segments = grid();
        const s = segments[segmentIndexAt(ms, segments)];
        return s.start + Math.round((ms - s.start) / s.beat) * s.beat;
    }

    function setLooping(on) {
        looping = on && !!loop;
        renderLoop();
        resetClicks();
        requestDraw();
    }

    function renderLoop() {
        $('loop').classList.toggle('on', looping);
        $('loop').setAttribute('aria-pressed', String(looping));
    }

    // Without a stretch picked, what's on screen (on the beats) is looped.
    function toggleLoop() {
        if (!loop) {
            const start = Math.max(0, onBeat(view.start + view.span * 0.02));
            const end = Math.min(report.duration, onBeat(view.start + view.span * 0.98));
            if (end - start < 50)
                return;
            loop = { start, end };
            setLooping(true);
            return;
        }
        setLooping(!looping);
    }
    $('loop').addEventListener('click', toggleLoop);

    // Back to the stretch's start once past its end (checked every 25 ms while playing, and every frame).
    function keepLooping() {
        if (!looping || player.paused || now() < loop.end)
            return;
        player.currentTime = loop.start / 1000;
        resetClicks();
    }

    // ---- playing -------------------------------------------------------------------------------------------------

    let audio = null; // Web Audio: the song is routed through it so the clicks share its timing
    let buses = null; // a volume for the song, the beat clicks and the onset clicks

    function ensureAudio() {
        if (audio)
            return audio;
        try {
            const context = new AudioContext();
            const bus = () => { const gain = context.createGain(); gain.connect(context.destination); return gain; };
            buses = { song: bus(), beats: bus(), onsets: bus(), map: bus() };
            context.createMediaElementSource(element).connect(buses.song);
            audio = context;
            applyVolumes();
        } catch {
            audio = null;
            buses = null;
        }
        return audio;
    }

    // ---- sample-locked playback ----------------------------------------------------------------------------------

    // The song as the browser decodes it (decodeAudioData), played through Web Audio. The clicks are then scheduled on
    // the clock its samples play on, so they land on the sample, where the <audio> element's position trails what is
    // heard and jitters. Slowed down, its pitch drops (no time-stretching). It stands in for the element where the
    // page uses one: currentTime (s), paused, playbackRate, play(), pause() and the play, pause and seeked events.
    // The song's time t (the analysis's) plays the decode at t + shiftMs.
    class ExactPlayer extends EventTarget {
        buffer = null;
        #shiftMs = 0;
        #source = null;
        #position = 0;  // the song's ms where it stopped, or where the source started
        #startedAt = 0; // the context time #position plays at
        #rate = 1;

        get paused() { return this.#source === null; }
        get endMs() { return this.buffer ? this.buffer.duration * 1000 - this.#shiftMs : 0; }
        get currentTime() { return this.#now() / 1000; }
        set currentTime(seconds) {
            this.#position = Math.max(0, seconds * 1000);
            if (this.#source)
                this.#start();
            this.dispatchEvent(new Event('seeked'));
        }
        get playbackRate() { return this.#rate; }
        set playbackRate(rate) {
            this.#restart(() => { this.#rate = rate; });
        }
        get shiftMs() { return this.#shiftMs; }
        set shiftMs(ms) {
            this.#restart(() => { this.#shiftMs = ms; });
        }

        async play() {
            if (!this.buffer || !audio)
                throw new Error('it isn\'t decoded yet');
            if (this.#source)
                return;
            if (this.#position >= this.endMs)
                this.#position = 0; // from the start again, as the element does once it ended
            this.#start();
            this.dispatchEvent(new Event('play'));
        }

        pause() {
            if (!this.#source)
                return;
            this.#position = this.#now();
            this.#stop();
            this.dispatchEvent(new Event('pause'));
        }

        unload() {
            this.pause();
            this.buffer = null;
            this.#shiftMs = 0;
            this.#position = 0;
        }

        #now() {
            return this.#source ? this.#position + (audio.currentTime - this.#startedAt) * 1000 * this.#rate : this.#position;
        }

        // Changes how it plays; playing, it goes on from where it is.
        #restart(change) {
            if (!this.#source)
                return change();
            this.#position = this.#now();
            change();
            this.#start();
        }

        #stop() {
            const source = this.#source;
            this.#source = null;
            source.onended = null;
            source.stop();
            source.disconnect();
        }

        #start() {
            if (this.#source)
                this.#stop();
            const source = audio.createBufferSource();
            source.buffer = this.buffer;
            source.playbackRate.value = this.#rate;
            source.connect(buses.song);
            const at = audio.currentTime + 0.02; // a moment ahead, so its first samples aren't cut
            const offset = (this.#position + this.#shiftMs) / 1000; // where in the decode
            if (offset >= 0)
                source.start(at, Math.min(offset, this.buffer.duration));
            else
                source.start(at - offset / this.#rate); // the song's time 0 comes before the decode's
            this.#startedAt = at;
            source.onended = () => {
                if (this.#source !== source)
                    return;
                this.#position = Math.min(this.#now(), this.endMs);
                this.#source = null;
                source.disconnect();
                this.dispatchEvent(new Event('pause'));
            };
            this.#source = source;
        }
    }
    const exact = new ExactPlayer();

    let decoding = null; // { file, done }: the song being decoded for `exact`
    let shift = null;    // how the decode lines up with the analysis (measureShift), once measured

    // Decodes the song for `exact`, once a song. False (and says why) when the browser can't.
    function decodeSong() {
        if (exact.buffer)
            return Promise.resolve(true);
        if (decoding?.file === song)
            return decoding.done;
        const file = song;
        const context = ensureAudio();
        if (!file || !context) {
            if (!context)
                showError('This browser can\'t play the song through Web Audio, so exact clicks are off.');
            return Promise.resolve(false);
        }
        shift = null;
        renderExactNote('Decoding the song in your browser…');
        const done = (async () => {
            try {
                const buffer = await context.decodeAudioData(await file.arrayBuffer());
                if (song !== file)
                    return false;
                exact.buffer = buffer;
                lineUp();
                return true;
            } catch (error) {
                if (song === file) {
                    showError(`Your browser couldn't decode the song itself (${error?.message || 'unknown format'}), so it plays as before.`);
                    $('exact').checked = false;
                    await useExact(false);
                }
                return false;
            } finally {
                if (decoding?.done === done)
                    decoding = null;
            }
        })();
        decoding = { file, done };
        return done;
    }

    // Has `exact` play the decode lined up with the analysis: shifted by how much later than the PC's decode the
    // browser's plays the song, when that could be measured.
    function lineUp() {
        if (report && exact.buffer) {
            shift = measureShift(exact.buffer, report.waveform);
            exact.shiftMs = shift?.sure ? shift.ms : 0;
            resetClicks();
        }
        renderExactNote();
    }

    // How much later than the analysis (the PC's decode) the browser's decode plays the song, in ms: the lag within
    // ±150 ms, to a tenth of a ms, that best lines up the decode's waveform with the PC's (the report's lowest and
    // highest sample of every 5 ms, against the song's peak), compared by how much each frame's swing rises over the
    // last (onsets, more than how loud a stretch is). Identical samples line up at 0. { ms, score, other, sure }: sure
    // when that lag stands out from the others. Null without the PC's waveform (older agents).
    function measureShift(buffer, waveform) {
        const frame = 1000 / waveform?.rate;
        if (!waveform || !Number.isInteger(frame))
            return null;
        const rate = buffer.sampleRate;
        const blocks = Math.floor(buffer.length * 1000 / rate);
        const frames = waveform.values.length / 2;
        if (blocks < 2000 || frames < 400)
            return null;

        // the mono mix's lowest and highest sample of every ms, and the song's peak as the PC takes it: the 99.99th
        // percentile of the samples' size
        const left = buffer.getChannelData(0);
        const right = buffer.numberOfChannels > 1 ? buffer.getChannelData(1) : null;
        const low = new Float32Array(blocks);
        const high = new Float32Array(blocks);
        let loudest = 0;
        for (let b = 0; b < blocks; b++) {
            const to = Math.floor((b + 1) * rate / 1000);
            let lo = 0;
            let hi = 0;
            for (let i = Math.floor(b * rate / 1000); i < to; i++) {
                const v = right ? (left[i] + right[i]) * 0.5 : left[i];
                if (v < lo) lo = v;
                else if (v > hi) hi = v;
            }
            low[b] = lo;
            high[b] = hi;
            loudest = Math.max(loudest, -lo, hi);
        }
        if (!(loudest > 0))
            return null;
        const bins = 4096;
        const counts = new Int32Array(bins);
        const samples = Math.floor(blocks * rate / 1000);
        for (let i = 0; i < samples; i++) {
            const v = right ? (left[i] + right[i]) * 0.5 : left[i];
            counts[Math.min(bins - 1, Math.floor(Math.abs(v) / loudest * bins))]++;
        }
        let peak = loudest;
        for (let bin = bins - 1, above = Math.floor(samples * 0.0001); bin > 0; bin--) {
            above -= counts[bin];
            if (above < 0) {
                peak = (bin + 1) / bins * loudest;
                break;
            }
        }

        // the decode's swing over a frame starting at each ms, and its rise over the frame before
        const clamp = (v) => Math.max(-1, Math.min(1, v / peak));
        const swing = new Float32Array(blocks);
        for (let t = 0; t + frame <= blocks; t++) {
            let lo = 0;
            let hi = 0;
            for (let k = t; k < t + frame; k++) {
                lo = Math.min(lo, low[k]);
                hi = Math.max(hi, high[k]);
            }
            swing[t] = (clamp(hi) - clamp(lo)) / 2;
        }
        const rise = new Float32Array(blocks);
        for (let t = frame; t < blocks; t++)
            rise[t] = Math.max(0, swing[t] - swing[t - frame]);
        // the PC's, frame by frame
        const values = waveform.values;
        const pcRise = new Float32Array(frames);
        for (let f = 1; f < frames; f++) {
            const swingOf = (g) => (values[2 * g + 1] - values[2 * g]) / 254;
            pcRise[f] = Math.max(0, swingOf(f) - swingOf(f - 1));
        }
        const mean = (list) => list.reduce((a, b) => a + b, 0) / list.length;
        const riseMean = mean(rise);
        const pcMean = mean(pcRise);

        const range = 150;
        const scores = new Float64Array(2 * range + 1);
        let pcSpread = 0;
        let riseSpread = 0;
        for (let lag = -range; lag <= range; lag++) {
            let sum = 0;
            for (let f = 1; f < frames; f++) {
                const t = f * frame + lag;
                if (t < frame || t >= blocks)
                    continue;
                const a = pcRise[f] - pcMean;
                const b = rise[t] - riseMean;
                sum += a * b;
                if (lag === 0) {
                    pcSpread += a * a;
                    riseSpread += b * b;
                }
            }
            scores[lag + range] = sum;
        }
        const norm = Math.sqrt(pcSpread * riseSpread) || 1;
        for (let i = 0; i < scores.length; i++)
            scores[i] /= norm;

        let best = 0;
        for (let i = 1; i < scores.length; i++)
            if (scores[i] > scores[best])
                best = i;
        let other = -Infinity; // the best lag 20 ms or more away
        for (let i = 0; i < scores.length; i++)
            if (Math.abs(i - best) >= 20)
                other = Math.max(other, scores[i]);
        // between the ms, where a parabola through the peak and its neighbours tops
        let ms = best - range;
        if (best > 0 && best < scores.length - 1) {
            const [a, b, c] = [scores[best - 1], scores[best], scores[best + 1]];
            const curve = a - 2 * b + c;
            if (curve < 0)
                ms += 0.5 * (a - c) / curve;
        }
        const score = scores[best];
        const sure = best > 0 && best < scores.length - 1 && score >= 0.2 && score - other >= 0.05;
        return { ms: Math.round(ms * 10) / 10, score, other, sure };
    }

    function renderExactNote(text) {
        const note = $('exact-note');
        note.hidden = !$('exact').checked;
        if (note.hidden)
            return;
        if (text) {
            note.textContent = text;
            return;
        }
        const slowed = Number($('speed').value) < 1;
        const parts = [`Exact clicks: the song plays from your browser's own decode, so the clicks land on its samples${slowed ? '; slowed down, its pitch drops' : ''}.`];
        if (!exact.buffer)
            parts.push('It is decoded when you play.');
        else if (!shift)
            parts.push(report?.waveform
                ? 'It plays as decoded: there was too little of it to line up with your PC\'s.'
                : 'It plays as decoded: lining it up with your PC\'s decode needs the waveform, which a newer agent sends.');
        else if (!shift.sure)
            parts.push('It plays as decoded: no lag stood out to line it up with your PC\'s decode.');
        else if (Math.abs(shift.ms) < 1)
            parts.push('Your browser decodes the song where your PC did (within 1 ms).');
        else {
            const by = `${Math.abs(shift.ms).toFixed(1)} ms`;
            parts.push(`Your browser decodes the song ${by} ${shift.ms > 0 ? 'later' : 'earlier'} than your PC did, so it plays ${by} ${shift.ms > 0 ? 'earlier' : 'later'}: the song, the grid and the clicks line up as analysed.`);
        }
        note.textContent = parts.join(' ');
        note.title = shift ? `How well the two line up: ${shift.score.toFixed(2)} at that lag, ${shift.other.toFixed(2)} at the best one 20 ms or more away (1 is perfectly)` : '';
    }

    // Plays the song with `exact` (on) or the element, going on from where it was.
    async function useExact(on) {
        const target = on ? exact : element;
        if (target === player)
            return renderExactNote();
        if (on && song && !(await decodeSong())) {
            $('exact').checked = false;
            return renderExactNote();
        }
        const at = now();
        const playing = !player.paused;
        player.pause();
        player = target;
        player.playbackRate = Number($('speed').value);
        player.currentTime = at / 1000;
        resetClicks();
        renderExactNote();
        if (playing)
            await play();
        requestDraw();
    }

    if (typeof AudioContext === 'undefined')
        $('exact-toggle').hidden = true;
    else {
        try {
            $('exact').checked = localStorage.getItem('taiko.exact') === 'on';
        } catch {
            // private browsing: off
        }
        if ($('exact').checked)
            player = exact; // the song is decoded once there is one
    }
    $('exact').addEventListener('change', () => {
        try {
            localStorage.setItem('taiko.exact', $('exact').checked ? 'on' : 'off');
        } catch {
            // not remembered
        }
        useExact($('exact').checked);
    });

    // ---- volumes -------------------------------------------------------------------------------------------------

    // Sliders go 0–100; the gain follows the square, which sounds closer to even steps. The clicks' default (60) is
    // their designed loudness, so they can go a little under 3× louder.
    const volumes = { song: $('vol-song'), beats: $('vol-beats'), onsets: $('vol-onsets'), map: $('vol-map') };
    const loudness = { song: 100, beats: 60, onsets: 60, map: 60 };
    const gainOf = (name) => (Number(volumes[name].value) / loudness[name]) ** 2;

    function applyVolumes() {
        for (const name of Object.keys(volumes))
            volumes[name].title = `${volumes[name].value}%`;
        if (!buses) {
            element.volume = Math.min(1, gainOf('song')); // without Web Audio, the song's own volume
            return;
        }
        element.volume = 1; // the song's bus sets it instead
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
            const toggle = { beats: $('click-beats'), onsets: $('click-onsets'), map: $('click-map') }[name] ?? null;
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
        if (player === exact && !exact.buffer && !(await decodeSong()))
            return;
        if (looping && (now() < loop.start || now() >= loop.end))
            player.currentTime = loop.start / 1000;
        resetClicks();
        await player.play().catch((error) => showError(`The browser couldn't play the song: ${error.message}`));
    }

    function pause() {
        player.pause();
    }

    $('play').addEventListener('click', togglePlay);
    // Clicks are scheduled on a timer of their own: animation frames stop while the tab is in the background.
    // Both players send these; only the one playing the song counts (the other's last pause arrives after a switch).
    let clickTimer = null;
    const onPlay = (event) => {
        if (event.currentTarget !== player)
            return;
        $('play').textContent = '❚❚';
        $('play').setAttribute('aria-label', 'Pause');
        clearInterval(clickTimer);
        clickTimer = setInterval(() => { keepLooping(); scheduleClicks(); }, 25);
        tick();
    };
    const onPause = (event) => {
        if (event.currentTarget !== player)
            return;
        $('play').textContent = '▶';
        $('play').setAttribute('aria-label', 'Play');
        clearInterval(clickTimer);
        requestDraw();
    };
    const onSeeked = (event) => {
        if (event.currentTarget !== player)
            return;
        resetClicks();
        requestDraw();
    };
    for (const target of [element, exact]) {
        target.addEventListener('play', onPlay);
        target.addEventListener('pause', onPause);
        target.addEventListener('seeked', onSeeked);
    }
    $('speed').addEventListener('change', () => {
        element.playbackRate = exact.playbackRate = Number($('speed').value);
        resetClicks();
        renderExactNote();
    });

    function keepInView() {
        view.start = now() - view.span * 0.3;
        clampView();
    }

    function tick() {
        if (player.paused || !report)
            return;
        keepLooping();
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
    $('click-off').addEventListener('change', resetClicks);
    $('click-map').addEventListener('change', resetClicks);

    function scheduleClicks() {
        const beats = $('click-beats').checked;
        const onsets = $('click-onsets').checked;
        const offs = $('click-off').checked;
        const map = $('click-map').checked ? currentMap() : null;
        if (!report || player.paused || !audio || !buses || audio.state !== 'running' || (!beats && !onsets && !offs && !map))
            return;
        const at = now();
        const rate = player.playbackRate || 1;
        let horizon = at + 150 * rate;
        if (looping && at < loop.end)
            horizon = Math.min(horizon, loop.end - 1); // what's past the end plays again from the start
        if (scheduledTo === null || scheduledTo < at - 60 || scheduledTo > horizon + 1000)
            scheduledTo = at - 1; // a click right on the playhead (after a seek to a beat) still plays
        if (horizon <= scheduledTo)
            return;
        const base = audio.currentTime;
        const when = (ms) => base + Math.max(0, ms - at) / 1000 / rate;

        if (beats) {
            const segments = grid();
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
            for (let i = firstAfter(ticks, scheduledTo); i < ticks.length && ticks[i].time <= horizon; i++)
                blip(buses.onsets, when(ticks[i].time), 3200, 0.06 + 0.2 * Math.min(1, ticks[i].strength), 'triangle', 0.018);
        }
        if (offs) {
            // off the grid: a lower tock, where it was heard
            const list = report.offs;
            for (let i = firstAfter(list, scheduledTo); i < list.length && list[i].time <= horizon; i++)
                blip(buses.onsets, when(list[i].time), 880, 0.08 + 0.22 * Math.min(1, list[i].strength), 'triangle', 0.03);
        }
        if (map) {
            const notes = map.notes;
            for (let i = firstAfter(notes, scheduledTo); i < notes.length && notes[i].time <= horizon; i++)
                drum(when(notes[i].time), notes[i].kat, notes[i].big);
            // a drum roll ticks every quarter beat (osu!taiko's rate), a swell starts with a don
            for (const roll of map.rolls) {
                if (roll.end <= scheduledTo || roll.start > horizon)
                    continue;
                if (roll.swell) {
                    if (roll.start > scheduledTo)
                        drum(when(roll.start), false, roll.big);
                    continue;
                }
                const step = map.segments[segmentIndexAt(roll.start, map.segments)].beat / 4;
                for (let k = Math.max(0, Math.ceil((scheduledTo - roll.start) / step + 1e-9)); roll.start + k * step <= Math.min(roll.end, horizon); k++)
                    if (roll.start + k * step > scheduledTo)
                        blip(buses.map, when(roll.start + k * step), 2400, roll.big ? 0.16 : 0.11, 'triangle', 0.02);
            }
        }
        scheduledTo = horizon;
    }

    // The first item of `list` (sorted by time) strictly after `ms`.
    function firstAfter(list, ms) {
        let lo = 0;
        let hi = list.length;
        while (lo < hi) { const mid = (lo + hi) >> 1; if (list[mid].time <= ms) lo = mid + 1; else hi = mid; }
        return lo;
    }

    // A drum: a don is a low thump falling in pitch, a kat a short bright rim click; big ones are louder.
    function drum(when, kat, big) {
        const oscillator = audio.createOscillator();
        const gain = audio.createGain();
        const volume = big ? 0.55 : 0.36;
        if (kat) {
            oscillator.type = 'square';
            oscillator.frequency.setValueAtTime(1650, when);
            gain.gain.setValueAtTime(volume * 0.32, when);
            gain.gain.exponentialRampToValueAtTime(0.0001, when + 0.045);
        } else {
            oscillator.type = 'sine';
            oscillator.frequency.setValueAtTime(190, when);
            oscillator.frequency.exponentialRampToValueAtTime(80, when + 0.09);
            gain.gain.setValueAtTime(volume, when);
            gain.gain.exponentialRampToValueAtTime(0.0001, when + 0.12);
        }
        oscillator.connect(gain).connect(buses.map);
        oscillator.start(when);
        oscillator.stop(when + 0.13);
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

    // A mapset generated on the Generate page, handed over to be seen here (handoff.js).
    async function takeHandoff() {
        const query = new URLSearchParams(location.search);
        if (query.get('from') !== 'generate')
            return;
        history.replaceState(null, '', '/analyze');
        let file = null;
        try {
            file = await window.taikoHandoff.take(10 * 60 * 1000, 'set');
        } catch {
            file = null;
        }
        const note = $('handoff-note');
        note.hidden = false;
        note.textContent = file
            ? `The mapset just generated, ${file.name}: its song is analysed on your PC and its difficulties are drawn over what the mapper heard.`
            : 'The mapset didn\'t make it from the Generate page: download it there and drop it here.';
        if (file)
            await chooseFiles([file]);
    }
    takeHandoff();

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
