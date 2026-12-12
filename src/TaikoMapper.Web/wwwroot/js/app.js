// The generator page: pairs this browser with the person's PC, sends a song to it, shows the job live (SignalR) and
// offers the finished .osz. The PC (the TaikoMapper agent) does the work; the site only passes messages along.
(() => {
    'use strict';

    const $ = (id) => document.getElementById(id);
    const stars = (value) => `${Number(value).toFixed(2)}★`;
    const storage = {
        get(key) { try { return localStorage.getItem(key); } catch { return null; } },
        set(key, value) { try { localStorage.setItem(key, value); } catch { /* private mode: not remembered */ } },
    };

    let agent = { online: false, agent: null, pairedCount: 0 };
    let job = null; // { id, rows: [tr…] }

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

    function showError(message) {
        $('form-error').textContent = message || '';
    }

    // ---- your PC -------------------------------------------------------------------------------------------------

    function renderAgent(status) {
        agent = status;
        const line = $('pc-status');
        if (status.online) {
            const info = status.agent;
            line.textContent = `Connected: ${info.name} · model ${info.model} · agent ${info.version}`;
            line.className = 'status ok';
        } else {
            line.textContent = status.pairedCount > 0
                ? 'Your PC is paired but not connected: start the agent on it.'
                : 'No PC is paired with this browser yet.';
            line.className = 'status warn';
        }
        $('pair').hidden = status.online;
        fillAuthors(status.online ? status.agent.authors : []);
        updateGenerate();
    }

    function fillAuthors(authors) {
        const select = $('author');
        const current = select.value;
        select.replaceChildren(new Option('Generic (all mappers blended)', ''));
        for (const author of [...authors].sort((a, b) => a.localeCompare(b)))
            select.add(new Option(author, author));
        select.value = authors.includes(current) ? current : '';
    }

    $('pair-button').addEventListener('click', async () => {
        try {
            const pairing = await api('/api/pairing', { method: 'POST' });
            $('pair-code').textContent = pairing.code;
            $('pair-expiry').textContent = `valid until ${new Date(pairing.expires).toLocaleTimeString()}`;
            $('pair-command').textContent = `taikomapper-agent --server ${pairing.server} --pair ${pairing.code}`;
            $('pair-details').hidden = false;
        } catch (error) {
            $('pc-status').textContent = error.message;
        }
    });

    // The agent download, when the site hosts it.
    api('/api/downloads').then((downloads) => {
        if (!downloads.agent)
            return;
        $('agent-download').hidden = false;
        $('agent-size').textContent = `(${(downloads.agent.bytes / 1024 / 1024).toFixed(0)} MB, ${new Date(downloads.agent.updated).toLocaleDateString()})`;
        $('no-download').hidden = true;
    }).catch(() => {});

    // ---- the song ------------------------------------------------------------------------------------------------

    let song = null;
    let link = null; // or a YouTube link to it, which the PC fetches (and names the song after)
    const dropText = $('drop-label').textContent;
    const linkPattern = /^https?:\/\/(www\.|m\.|music\.)?(youtube\.com|youtu\.be)\/\S+$/i;

    function chooseSong(file) {
        if (!file)
            return;
        if (link) {
            $('song-link').value = '';
            chooseLink('');
        }
        song = file;
        $('drop-label').textContent = `${file.name} · ${(file.size / 1024 / 1024).toFixed(1)} MB`;
        $('drop').classList.add('chosen');

        // "Artist - Title.mp3" fills the metadata the person hasn't typed yet.
        const base = file.name.replace(/\.[^.]+$/, '');
        const dash = base.indexOf(' - ');
        if (dash > 0) {
            if (!$('artist').value) $('artist').value = base.slice(0, dash).trim();
            if (!$('title').value) $('title').value = base.slice(dash + 3).trim();
        } else if (!$('title').value) {
            $('title').value = base;
        }
        updateGenerate();
    }

    // A song chosen here after one came from the analysis page: that song's timing doesn't fit it.
    let handedOver = false;
    function chooseByHand(file) {
        if (file && handedOver) {
            handedOver = false;
            $('bpm').value = '';
            $('offset').value = '';
            $('handoff-note').hidden = true;
        }
        chooseSong(file);
    }

    // A link instead of a file: title and artist may stay empty, the PC names the song after the video.
    function chooseLink(text) {
        link = linkPattern.test(text) ? text : null;
        $('song-link').classList.toggle('invalid', Boolean(text) && !link);
        $('link-note').hidden = !link;
        if (link && song) {
            song = null;
            $('audio').value = '';
            $('drop-label').textContent = dropText;
            $('drop').classList.remove('chosen');
        }
        for (const id of ['title', 'artist']) {
            $(id).required = !link;
            $(id).placeholder = link ? 'from the video' : '';
        }
        updateGenerate();
    }

    $('song-link').addEventListener('input', (event) => chooseLink(event.target.value.trim()));
    $('audio').addEventListener('change', (event) => chooseByHand(event.target.files[0]));
    const drop = $('drop');
    drop.addEventListener('dragover', (event) => { event.preventDefault(); drop.classList.add('over'); });
    drop.addEventListener('dragleave', () => drop.classList.remove('over'));
    drop.addEventListener('drop', (event) => {
        event.preventDefault();
        drop.classList.remove('over');
        chooseByHand(event.dataTransfer.files[0]);
    });

    $('creator').value = storage.get('taiko.creator') || '';

    // ---- difficulties --------------------------------------------------------------------------------------------

    function addDifficulty(name = '', target = 4) {
        const row = document.createElement('tr');
        row.innerHTML = `
            <td><input class="name" maxlength="200" placeholder="auto"></td>
            <td><input class="stars" type="number" min="0.5" max="15" step="0.1" required></td>
            <td><button type="button" class="remove" title="Remove">✕</button></td>`;
        row.querySelector('.name').value = name;
        row.querySelector('.stars').value = target;
        row.querySelector('.remove').addEventListener('click', () => { row.remove(); updateGenerate(); });
        $('difficulties').append(row);
        updateGenerate();
    }

    $('add-difficulty').addEventListener('click', () => {
        const last = [...$('difficulties').querySelectorAll('.stars')].map((input) => Number(input.value)).pop();
        addDifficulty('', Math.min(15, (last || 3) + 1));
    });
    for (const [name, target] of [['', 2.5], ['', 3.6], ['', 4.8]])
        addDifficulty(name, target);

    function difficulties() {
        return [...$('difficulties').querySelectorAll('tr')].map((row) => ({
            name: row.querySelector('.name').value.trim() || null,
            stars: Number(row.querySelector('.stars').value),
        }));
    }

    function updateGenerate() {
        const busy = job && !job.finished;
        $('generate').disabled = !agent.online || !(song || link) || busy || difficulties().length === 0;
    }

    // ---- start a job ---------------------------------------------------------------------------------------------

    $('job-form').addEventListener('submit', async (event) => {
        event.preventDefault();
        showError('');

        const request = {
            title: $('title').value.trim(),
            artist: $('artist').value.trim(),
            creator: $('creator').value.trim(),
            source: $('source').value.trim(),
            tags: $('tags').value.trim(),
            difficulties: difficulties(),
            author: $('author').value || null,
            // The site takes a 32-bit integer seed: round and clamp whatever was typed.
            seed: Math.max(-2147483648, Math.min(2147483647, Math.round(Number($('seed').value) || 0))),
            temperature: Number($('temperature').value) || 0.8,
            bursts: Number($('bursts').value) || 0,
        };
        if (link)
            request.songUrl = link;
        if (!request.creator)
            return showError('Fill in the creator.');
        if (!link && (!request.title || !request.artist))
            return showError('Fill in the title and the artist.');
        if (request.difficulties.some((d) => !(d.stars >= 0.5 && d.stars <= 15)))
            return showError('Star ratings must be between 0.5 and 15.');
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
        storage.set('taiko.creator', request.creator);

        const form = new FormData();
        if (!link)
            form.append('audio', song, song.name);
        form.append('request', JSON.stringify(request));

        $('generate').disabled = true;
        showJob(null, request);
        try {
            const started = await upload(form);
            job.id = started.jobId;
            setStage('Waiting for your PC…');
            // A fast PC may already have reported steps before the upload's answer arrived: catch up.
            await restore().catch(() => {});
        } catch (error) {
            job = null;
            $('job').hidden = true;
            showError(error.message);
            updateGenerate();
        }
    });

    function upload(form) {
        return new Promise((resolve, reject) => {
            const request = new XMLHttpRequest();
            const bar = $('upload-progress');
            request.open('POST', '/api/jobs');
            request.setRequestHeader('X-Taiko', '1');
            request.responseType = 'json';
            request.upload.onprogress = (event) => {
                if (event.lengthComputable) bar.value = event.loaded / event.total;
            };
            request.onload = () => {
                bar.hidden = true;
                if (request.status === 401) location.href = '/login';
                if (request.status >= 200 && request.status < 300) resolve(request.response);
                else reject(new Error(request.response?.detail || `The site answered ${request.status}.`));
            };
            request.onerror = () => { bar.hidden = true; reject(new Error('The upload failed: check your connection.')); };
            bar.value = 0;
            bar.hidden = false;
            setStage(link ? 'Sending the link…' : 'Sending the song…');
            request.send(form);
        });
    }

    // ---- the job, live -------------------------------------------------------------------------------------------

    // "Artist - Title", or, for a song from a link the PC hasn't named yet, the link.
    function songName(request) {
        return request.artist && request.title ? `${request.artist} - ${request.title}` : request.songUrl;
    }

    function showJob(id, request) {
        job = { id, rows: [], finished: false, name: songName(request), fromLink: Boolean(request.songUrl), timing: '' };
        $('job').hidden = false;
        $('download').hidden = true;
        $('to-analysis').hidden = true;
        const timing = [
            request.bpm != null ? `${+request.bpm.toFixed(2)} BPM` : null,
            request.offsetMs != null ? `offset ${Math.round(request.offsetMs)} ms` : null,
        ].filter(Boolean);
        job.timing = timing.length ? ` · ${timing.join(', ')} set by hand` : '';
        $('job-title').textContent = job.name + job.timing;
        const body = $('job-difficulties');
        body.replaceChildren();
        for (const difficulty of request.difficulties) {
            const row = document.createElement('tr');
            row.innerHTML = '<td class="name"></td><td class="target"></td><td class="now"></td><td class="notes"></td>';
            row.querySelector('.name').textContent = difficulty.name || 'auto';
            row.querySelector('.target').textContent = stars(difficulty.stars);
            body.append(row);
            job.rows.push(row);
        }
        updateGenerate();
    }

    function setStage(text, kind = '') {
        const line = $('job-stage');
        line.textContent = text;
        line.className = `status ${kind}`;
    }

    const stageText = {
        Queued: () => 'Waiting for your PC…',
        Downloading: (p) => p.title
            ? 'Your PC has the song: analysing it next…'
            : job.fromLink ? 'Your PC is fetching the song from YouTube…' : 'Your PC is downloading the song…',
        Analyzing: () => 'Analysing the song (timing, rhythm)…',
        Attempt: (p) => `Generating ${p.difficultyName} (${p.difficultyIndex + 1}/${p.difficultyCount})…`,
        DifficultyDone: (p) => `Generating… ${p.difficultyIndex + 1}/${p.difficultyCount} done`,
        Packaging: () => 'Packaging the .osz…',
        Uploading: () => 'Sending the .osz…',
    };

    function applyProgress(progress) {
        if (stageText[progress.stage])
            setStage(stageText[progress.stage](progress));
        // A song from a link, named by the PC after its video.
        if (progress.artist && progress.title) {
            job.name = `${progress.artist} - ${progress.title}`;
            $('job-title').textContent = job.name + job.timing;
        }
        const row = job.rows[progress.difficultyIndex];
        if (!row)
            return;
        row.querySelector('.name').textContent = progress.difficultyName;
        row.querySelector('.now').textContent = progress.stage === 'DifficultyDone'
            ? stars(progress.starRating)
            : `try ${progress.attempt} → ${stars(progress.starRating)}`;
        row.classList.toggle('done', progress.stage === 'DifficultyDone');
    }

    function applyResult(result) {
        job.finished = true;
        result.difficulties.forEach((difficulty, index) => {
            const row = job.rows[index];
            if (!row) return;
            row.querySelector('.name').textContent = difficulty.name;
            const settings = difficulty.overallDifficulty != null ? ` · OD ${difficulty.overallDifficulty} · HP ${difficulty.drainRate}` : '';
            row.querySelector('.now').textContent = stars(difficulty.starRating) + settings + (difficulty.thinned ? ' · thinned' : '');
            row.querySelector('.notes').textContent = difficulty.notes;
            row.classList.add('done');
        });
        setStage(`Done in ${result.seconds.toFixed(1)} s on your PC.`, 'ok');
        const link = $('download');
        link.href = `/api/jobs/${job.id}/result`;
        link.hidden = false;
        $('to-analysis').hidden = typeof window.taikoHandoff === 'undefined';
        updateGenerate();
    }

    // The mapset generated, on the analysis page: its song and its difficulties, over what the mapper heard. The
    // .osz waits in this browser for the page change (handoff.js), and the analysis page sends it to the PC as any.
    $('to-analysis').addEventListener('click', async () => {
        const button = $('to-analysis');
        button.disabled = true;
        try {
            const response = await fetch(`/api/jobs/${job.id}/result`, { credentials: 'same-origin' });
            if (!response.ok)
                throw new Error(`the site answered ${response.status}`);
            const name = `${job.name.replace(/[\\/:*?"<>|]/g, '')}.osz`;
            await window.taikoHandoff.put(new File([await response.blob()], name), 'set');
            location.href = '/analyze?from=generate';
        } catch (error) {
            setStage(`The mapset couldn't be handed to the analysis page: ${error.message}. Download it and drop it there.`, 'error');
            button.disabled = false;
        }
    });

    function applyFailure(message) {
        job.finished = true;
        setStage(message, 'error');
        updateGenerate();
    }

    // Picks up the latest job after a reload (or a reconnection that missed messages).
    async function restore() {
        const jobs = await api('/api/jobs');
        if (!jobs.length)
            return;
        const latest = jobs[0];
        showJob(latest.id, latest.request);
        for (const progress of latest.difficulties)
            applyProgress(progress);
        if (latest.latest)
            applyProgress(latest.latest);
        if (latest.result)
            applyResult(latest.result);
        else if (latest.error)
            applyFailure(latest.error);
        else if (latest.stage === 'Queued')
            setStage(stageText.Queued());
    }

    // ---- hub -----------------------------------------------------------------------------------------------------

    const hub = new signalR.HubConnectionBuilder()
        .withUrl('/hubs/browser')
        .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
        .build();

    hub.on('Agent', renderAgent);
    hub.on('Progress', (progress) => { if (job && progress.jobId === job.id) applyProgress(progress); });
    hub.on('Finished', (result) => { if (job && result.jobId === job.id) applyResult(result); });
    hub.on('Failed', (jobId, message) => { if (job && jobId === job.id) applyFailure(message); });
    hub.onreconnecting(() => { $('pc-status').textContent = 'Reconnecting to the site…'; $('pc-status').className = 'status warn'; });
    hub.onreconnected(() => restore().catch(() => {}));
    hub.onclose(() => { $('pc-status').textContent = 'Lost the connection to the site: reload the page.'; $('pc-status').className = 'status error'; });

    async function start() {
        try {
            await hub.start();
            await restore();
        } catch {
            $('pc-status').textContent = 'Can\'t reach the site: retrying…';
            setTimeout(start, 5000);
        }
    }
    start();

    // ---- from the analysis page ----------------------------------------------------------------------------------

    // The analysis page sends the song it analysed (and the timing it settled on) here: take them, then forget them
    // from the address so a reload doesn't repeat it.
    async function takeHandoff() {
        const query = new URLSearchParams(location.search);
        if (query.get('from') !== 'analysis')
            return;
        history.replaceState(null, '', '/');

        for (const name of ['bpm', 'offset']) {
            const value = query.get(name);
            if (value !== null && value.trim() !== '' && Number.isFinite(Number(value))) {
                $(name).value = value;
                $('timing').open = true;
            }
        }

        let file = null;
        try {
            if (typeof window.taikoHandoff !== 'undefined')
                file = await window.taikoHandoff.take();
        } catch {
            file = null;
        }
        const timed = $('bpm').value !== '' || $('offset').value !== '';
        const note = $('handoff-note');
        note.hidden = false;
        if (file) {
            chooseSong(file);
            handedOver = true;
            note.textContent = timed
                ? 'The song and the timing you settled on come from the analysis page.'
                : 'The song comes from the analysis page; its timing will be detected as it was there.';
        } else {
            note.textContent = timed
                ? 'The timing comes from the analysis page, but the song didn\'t make it: choose it again.'
                : 'The song didn\'t make it from the analysis page: choose it again.';
        }
    }
    takeHandoff();
})();
