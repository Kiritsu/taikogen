# 8. The website and the agent

The website lets friends make mapsets without the command line: drop a song, fill in the metadata, list the
difficulties, press **Generate**, download the `.osz`. Under **Style and randomness**: the mapper style, the seed, the
temperature and **Bursts** (fewer, as the style maps them, more, many more; [§5.4](05-generation.md#54-hitting-the-target-difficulty)). It can also **analyse a song** (8.3): show its tempo, beat grid,
onsets and spectrum on a timeline you can zoom and play along with. Neither runs on the website's server: they run on
the person's own PC, in a small helper — the **agent** — that the site sends the job to.

```
  browser (page) ──HTTP──▶  website (relay)  ◀──SignalR──  agent on the person's PC
        ▲                      │     ▲                       │ generate (plain-C# model,
        └────── SignalR ───────┘     └──── HTTP: song ↓ .osz ↑┘ official star rating, .osz)
```

Three projects:

- [`TaikoMapper.Remote`](../src/TaikoMapper.Remote) — the protocol: hub paths and method names
  ([`Protocol`](../src/TaikoMapper.Remote/Protocol.cs)) and the messages
  ([`Messages`](../src/TaikoMapper.Remote/Messages.cs)): `JobRequest`, `JobAssignment`, `JobProgress`,
  `JobResult`, `AnalysisRequest`, `AnalysisAssignment`, `AgentInfo`, `AgentStatus`, and `JobLimits` (what both ends
  accept), plus the analysis report ([`AnalysisReport`](../src/TaikoMapper.Remote/AnalysisReport.cs)). Depends on
  nothing.
- [`TaikoMapper.Web`](../src/TaikoMapper.Web) — the site (ASP.NET Core: Razor Pages, a little JavaScript, SignalR). It
  depends only on the protocol, so the server never carries the mapper, the model or osu!'s libraries.
- [`TaikoMapper.Agent`](../src/TaikoMapper.Agent) — the helper, a console program (`taikomapper-agent`). It runs the same
  generation as `generate` ([docs/05](05-generation.md)): `StyleGenerator.GenerateMapset` with the plain-C# model, then
  `MapsetPackager`; and the same analysis as generation starts from, for the analysis page
  ([`SongAnalyzer`](../src/TaikoMapper.Agent/SongAnalyzer.cs)). Friends download it from the site (8.4).

## 8.1 Who is who

- **No password by default.** The site is open: anyone with the link can use it, but only with a PC of their own
  running the agent, so it costs the server little. An optional shared password (stored as a salted hash,
  `Access__PasswordHash`, made by `dotnet TaikoMapper.Web.dll hash-password`) signs a browser in for 30 days, with
  failed attempts throttled; removing the setting opens the site again.
- **Workspaces.** Each browser gets a random id in a long-lived cookie — its *workspace*. A workspace has its own
  paired PCs and its own jobs, so friends sharing the password don't see each other's. There are no accounts: another
  browser is another workspace.
- **Pairing.** The page asks for a code (`XXXX-XXXX`, single use, 10 minutes). Started with it, the agent trades it
  for a token of its own, which it keeps in `%APPDATA%/TaikoMapper/agent.json` and sends on every connection. The site
  keeps only the token's SHA-256 (in `agents.json`), so pairings survive restarts. Wrong codes are throttled. A PC can
  be forgotten (`DELETE /api/agents/{id}`): its token stops working and its connection is dropped.

## 8.2 A job

1. **The page uploads** the song and the request (`POST /api/jobs`, a form). The site checks it (`.mp3`/`.ogg`/`.wav`,
   up to 64 MB, 1–10 difficulties of 0.5–15★, the style exists on the PC), needs the PC to be connected, and allows one
   running job per workspace (a mapset or an analysis: the PC works through them one at a time). It stores the song in
   the job's folder and sends the agent `Assign`. The request may carry a `bpm` and/or `offsetMs` set by hand (the
   page's "Set the timing by hand"; same limits as the analysis page): an offset pins a single timing section, a BPM
   alone keeps the offset and drift detection. An agent without `timing` in its `AgentInfo.Features` would silently
   ignore them, so the site refuses such a job (409) and tells the person to update the agent; jobs without timing
   still run on older agents. The analysis page can hand a song and its timing over: it opens `/?from=analysis&bpm=…&offset=…`
   and this page takes the song from the browser's storage, fills the timing in and clears the address.

   **Or a link to the song.** Instead of a file, the page can send a YouTube link (`songUrl` in the request, no
   `audio`; youtube.com, music.youtube.com or youtu.be, up to 300 characters). Then the title and artist may stay
   empty. An agent without `links` in its features is refused (409). The site keeps no song for such a job: the agent
   fetches it ([`LinkedSongs`](../src/TaikoMapper.Agent/LinkedSongs.cs), with
   [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode), MIT). It takes the video's best AAC audio, refuses live
   streams and videos over 15 minutes, and makes it an `.mp3` (192 kbps) with Windows' Media Foundation, since osu!
   plays `.mp3` and `.ogg` but not `.m4a`. It names what was left empty after the video
   ([`SongNames`](../src/TaikoMapper.Agent/SongNames.cs)):
   - "Artist - Title" splits at the dash.
   - A YouTube Music "Artist - Topic" channel is the artist.
   - "Artist「Title」" splits at the brackets.
   - Otherwise the channel is the artist.
   - Noise such as "(Official Video)", "【MV】" or "[Lyrics]" is dropped; "(feat. …)" or "【… Remix】" stays.

   It reports the names with its `Downloading` step (`JobProgress.Artist`/`Title`). The site renames the job, so the
   page, a reload and the download (`Artist - Title.osz`) all use them.
2. **The agent downloads** the song (`GET /api/agent/jobs/{id}/audio`, with its token) and generates. Every step goes
   back over the hub — downloading, analysing, each difficulty's search attempts with their star ratings, packaging,
   uploading — and the site forwards it to the workspace's pages, which show it live.
3. **The agent uploads** the `.osz` (`PUT /api/agent/jobs/{id}/result`) and calls `Finish` with each difficulty's
   result; the page shows them and offers the download (`GET /api/jobs/{id}/result`, named `Artist - Title.osz`).
4. If something goes wrong, the agent calls `Fail` with a message for the page. A job that reports nothing for two
   minutes, or that its PC no longer runs after reconnecting (it restarted), is failed by the site.

Jobs live in memory; their files (song, `.osz`) are deleted an hour after the job's last activity (a running job keeps
reporting, so it is never deleted under its PC) and whenever the site restarts. A reload of the page picks the latest job up again (`GET /api/jobs`).

**Why the song goes through the server.** The page and the agent can't talk directly (a website calling a program on
`localhost` is increasingly blocked by browsers, and the PC is usually behind a router), so the site relays: the
song goes up, the agent fetches it, and both files are deleted within the hour. The agent only connects *out* to the
site, so nothing on the PC needs to be reachable from the internet.

**Changes need a header.** Every request that changes something carries `X-Taiko: 1`. Browsers only add custom headers
to cross-site requests after a CORS check this site never grants, so a page elsewhere can't use a visitor's cookies
here (on top of `SameSite=Lax` cookies).

## 8.3 Analysing a song

**Analyse a song** (`/analyze`) shows what the mapper hears. The song goes to the PC like a mapset's
(`POST /api/analyses`, with an optional BPM and offset set by hand; the agent gets `Analyze`), and the PC runs the
analysis generation starts from ([docs/02](02-audio-analysis.md)) — tempo and offset detection, onset detection, grid
snapping — plus a spectrogram. It uploads the result as an `AnalysisReport` (JSON, about 1 MB for a 5-minute song:
signals are one byte a frame, base64), which the page fetches (`GET /api/analyses/{id}/result`; where it is:
`GET /api/analyses/{id}`). It takes a few seconds; nothing is kept on the PC.

The page plays the song from the browser (it never downloads it back) and draws the report on a timeline:

- **an overview** of the whole song, where it is busy (the onset strength, smoothed), with the part shown below;
- **the waveform**, as the PC decoded the song: each 5 ms frame's lowest and highest sample against the song's peak
  (its 99.99th percentile), so a hit's attack can be seen against the beat lines (**Waveform** puts it away, remembered
  by the browser);
- **the spectrum**, 16 bands from the lowest up, each on its own scale, so a kick, a snare and a hi-hat read apart;
- **the onset strength** (spectral flux), the curve the onsets are picked from, with the bar a peak must clear to be
  one in orange (`OnsetPeakPicker.Thresholds`: the mean of 12 frames each side, times 1.5 — the report's `peaks`, with
  the closest two onsets are kept, about a 1/32 at the main tempo); pointing at it gives both;
- **the onsets**, each where it snapped to the grid and coloured by its divisor, in the osu! editor's colours (1/1, 1/2,
  1/4, 1/8, 1/16; 1/3, 1/6, 1/12), sized by strength, with a line back to where it was heard when that's off its tick;
- **the beat grid** behind them: bars (numbered), then beats, then finer divisors as you zoom in, and each timing
  section's start with its BPM;
- **the timing lane**: each onset's distance to the nearest quarter beat (late up, early down; ±30 ms fills it), and the
  trend of the stronger half of them (a weighted median over 4 s). On a well-timed song the trend lies on the middle
  line; a wrong offset moves it off, a slightly wrong tempo tilts it, and a step is the beat moving. Snapping can't show
  this: the 1/12 and 1/16 ticks catch nearly every onset within a few ms, so a grid 20 ms off still snaps;
- **the internals lane** (**Internals**, off at first, remembered): what timing detection weighed (`TimingTrace`,
  [docs/02](02-audio-analysis.md)) — the tempo of each 8 s window as found and snapped, the regions found (dashed) and
  used, and below each window's beat phase with the straight line its tempo was refined from (its slope in ms a
  minute), or with a BPM given by hand the drift against the last anchor, its tolerance and the re-anchors; a table
  under the sections gives each region's tempo found → refined → used, where the beat fold put the beat, the half-beat
  votes and their total (a close call when near 0) and its first beat.

Above the timeline, **the verdict** reads the timing lane for the person: the timing looks right, or the hits land N ms
late or early (with the first beat to try), drift from the song's first third to its last (with the tempo and first
beat a straight line through them gives), fall more between the beats than on them (half a beat off?), mostly miss
the grid, or the tempo detection nearly chose half, double or 1.5×. Its thresholds were measured on 400 ranked maps
of the corpus analysed on their human timing (and on it moved): a human offset is itself 3–10 ms from where the onsets
put the beat, so it hints from 8 ms of shift (found on 13% of ranked maps) and warns from 12 ms (5%); it hints at a
drift of 8 ms (3%), warns at 12 ms (1.5%), and gives no tempo for one past 20 ms, where the quarter beats wrap; it
warns of half a beat off when the strong hits weigh 1.25× more on the half beats (2.5% of ranked maps, 75% of them
moved by half a beat); and it gives no number where the strong hits are scattered over ±6 ms. On the detected grid
the shift is about 0 (that grid is fitted to the onsets): the shift speaks of a timing tried or set by hand. Each
problem has a **Try** button, and each timing section a **Try for the whole song** (its tempo and beat). Trying a timing
(those buttons, the BPM and first-beat nudges ±0.01/±0.1 BPM and ±1/±10 ms, the tempos below) changes the grid, the
clicks, the timing lane and the verdict at once: the onsets are snapped to it in the browser with the agent's rule
(`RhythmQuantizer`: the nearest tick of any divisor, the coarsest label, on the grid within 12 ms). **Analyse with
this timing** sends it to the PC; **Generate with this timing** opens the generator page with the song (kept in the
browser's IndexedDB for the page change, `wwwroot/js/handoff.js`) and the timing (in the link) — or, when nothing was
set by hand, the song alone, for the generator detects it the same way. A timing set by hand is one tempo for the whole
song, as the analysis takes it.

Scrolling zooms from the whole song down to a few beats; dragging moves, clicking seeks, and the playhead follows while
playing. Dragging along the bar numbers picks a stretch to **loop** (on the beats; Alt for anywhere), and the loop
button (or L) loops it, or what's on screen. **Beat clicks** (a click every beat, higher on bars) and **onset clicks**
(a tick on every snapped onset, at its tick; with **off-grid**, a lower tock on each onset off the grid, where it was
heard) play with the song through Web Audio, so a wrong tempo or offset is heard at once; the song and each kind of
click have their own volume (remembered by the browser), and **speed** plays it at ¾, ½ or ¼.
The `<audio>` element plays the song, its pitch kept when slowed, but its position trails what is heard and jitters,
so clicks scheduled from it land a little off. **Exact clicks** (remembered) plays it instead from the browser's own
decode (`decodeAudioData`) through an `AudioBufferSourceNode`, on the clock the clicks are scheduled on, so they land
on the sample; slowed down, its pitch drops. That decode is lined up with the analysis: the page finds the lag, within
±150 ms and to a tenth of a ms, that best matches its waveform to the PC's (how much each 5 ms frame's swing rises
over the last), says it, and plays the decode shifted by it when it stands out (a score of 0.2 or more and 0.05 above
any lag 20 ms away). The PC's own decode of a song, as a WAV, lines up at 0 (within 1 ms, a score of 0.99); Chrome
decodes the MP3 it came from 21 ms later than the PC (0.99), so the clicks the element plays may be that much off on
an MP3. Lining up needs the waveform: an older agent's analysis plays the decode as it is.
Below are the detected tempo and offset, other tempos to try (what detection weighed, half and double), the onsets'
count and how they snapped, and, when the analysis found several timing sections, a table of them: where each starts,
its tempo, how many of its onsets are on the grid and where its strong hits land (click one to go there). An older
agent, without `analysis` in its `AgentInfo.Features`, is told to update.

**Comparing with a map.** A beatmap set (`.osz`) dropped on the page brings its song and its `.osu` files; `.osu` files
alone are added to the song chosen. The browser only opens the archive (`wwwroot/js/osz.js`: the zip's directory and
the files wanted, unpacked with the browser's own `DecompressionStream`); the maps go to the PC with the song (form
files `map`, at most 16, each under 4 MB, `GET /api/agent/jobs/{id}/maps/{i}`), where osu!'s own decoder reads them
and osu!taiko's code says what each plays and its star rating
([`ReferenceMaps`](../src/TaikoMapper.Agent/ReferenceMaps.cs)): its timing points, notes and rolls come back in the
report's `maps`. Only osu!taiko maps: the mapper references no other ruleset, so a map for another mode, or a file
that isn't a map, comes back with why. The page then compares the busiest map (or the one chosen) with the analysis:
its timing; its beats against the grid's nearest (the tempo, or how it relates — double, half, 1.5×…; how far apart
they are, the median, and how many within 20 ms, as `timing-eval` counts them; most of them between ours, half a beat
off); its notes against the onsets (how many have one within 25 ms, and how late the onsets are heard against the
notes: osu!'s timeline against the analysis's, a check on the browser's decoding too); and the song file it plays,
when that isn't the one analysed. A lane under the onsets draws its own bars and beats in orange over the grid and its
notes as osu!taiko does (red dons, blue kats, big ones bigger, drum rolls yellow and swells orange over their length);
pointing at a note says what it is and how far the nearest onset is; **Map hits** plays them with the song as drums (a
falling thump for a don, a rim click for a kat, louder when big, a roll's ticks every quarter beat), with a volume of
their own. **Try its timing** makes its timing points the timing tried — one with several tempos can be looked at but not
analysed or generated with, as timing set by hand is one tempo. An agent without `maps` in its features is told to
update, and the song analysed alone. The Generate page's **See it on the analysis page**, once a mapset is done,
fetches its `.osz` and hands it over the same way as a song the other way (`handoff.js`, `/analyze?from=generate`):
the mapset generated, its song analysed and its difficulties drawn over what the mapper heard. A song chosen before the
PC is connected is analysed once it is.

**What the model thinks of a map.** With the maps, the PC's model reads each of them note by note
([`MapScorer`](../src/TaikoMapper.Ml/Evaluation/MapScorer.cs), packed by
[`ModelViews`](../src/TaikoMapper.Agent/ModelViews.cs) into the map's `model`): tick by tick on the map's own timing,
fed the map's own previous token as in training, with the song's features built exactly as training builds them
(`CorpusBuilder.Encode`, conditioned on the map's star rating), in its creator's learned style when the model learned
them, else the generic one. At each tick it says how likely each token was given the song and the map up to there,
training's class weights divided out (the empty tick weighed 0.2 in its loss, so its raw odds overstate a note). Each
note gets how likely a note was on its tick, its colour given a note, and its size given its colour; each roll, how
likely a roll of its kind was to start there; and every tick where a note was at least 2% likely is sent (time and
chance), notes or not. The maps are read side by side (9 maps of a 4-minute song: 12 s). A **model** lane under the
map's draws a bar per tick as tall as that chance: red or blue at the map's notes, over a dot, so a note the model
didn't expect is a dot with no bar, and grey where the map has none, so a tall grey bar is a note the model expected and
the author didn't place. Pointing at a note adds "model: 73% a note here, 91% this colour, 98% this size". The
comparison adds the mean over the map's notes and how many were even odds or better, colour and size agreement, the mean
by rhythm (each note's divisor against the map's own beats), the mean for notes with an onset heard within 25 ms and
without one (what the analysis doesn't hear, the model can't place), how many peaks of its curve at even odds or better
have no note of the map within 40 ms, and chips that jump to the least expected notes and to those peaks. A map by a
mapper the model learned may be one it trained on: there it knows the answers, and its view is only fair on maps it
never saw. Older agents send no `model`, and the page shows nothing more.

**Analysed lately.** The last five analyses are kept in the browser's own IndexedDB (`wwwroot/js/recent.js`, a
database of its own, `taiko-recent`: a line each to list, and the song, the maps sent with it, the timing asked for and
the report apart), so a reload or another visit opens one again — **Open** — without the PC, and **Analyse again**
sends it anew. A new analysis of the same song (its name and size) takes the old one's place; **Forget** drops one.
Nothing of it leaves the browser; one the browser won't keep (its storage full or limited) says so.

## 8.4 The agent your friends run

The site hands out the agent (**Download the agent** on the page) as one self-contained Windows file, published with
`dotnet publish src/TaikoMapper.Agent -c Release -r win-x64 -p:TorchBackend=none -p:AgentServer=<the site>` and put in
the site's data folder as `downloads/taikomapper-agent.exe`.

- **One file, ~60 MB.** No .NET install needed. It carries no libtorch (the model runs in plain C#; the build refuses
  to publish with it) and none of osu!'s game content or graphics/audio/video libraries — the agent only reads, rates
  and writes beatmaps. Those files were checked unused by generating without them.
- **Nothing to configure.** The site's address is built in, so the first run (a double-click) only asks for the
  pairing code. It then remembers the site and its token in `%APPDATA%/TaikoMapper/agent.json`; later runs just
  connect. Started by a double-click, its window stays open at the end so errors can be read.
- **The model comes from the site** ([`ModelSync`](../src/TaikoMapper.Agent/ModelSync.cs)): the agent asks the site
  for its model's version (the SHA-256 of `model.dat` + `model.dat.json`), downloads it into
  `%LOCALAPPDATA%/TaikoMapper/models` when it changed, checks the download against that version and deletes older
  copies. It checks again before every job, so a retrained model put on the site is picked up without anyone doing
  anything. `--model path/to/model.dat` uses a local one instead (`--site-model` goes back).
- **It updates itself** ([`AgentUpdate`](../src/TaikoMapper.Agent/AgentUpdate.cs)). The site gives paired PCs the
  SHA-256 of the agent it hands out (`GET /api/agent/release`) and the file (`/api/agent/release/file`). The agent
  compares it with its own file when it starts, and again each time it reconnects while idle (a deploy restarts the
  site, so every connected agent reconnects then; jobs already waiting go first). When it differs, it downloads it
  next to itself (`taikomapper-agent.exe.new`), checks it against that hash and hands over: the new one waits for the
  old one to end, copies itself over it and starts it with the same options (not the used pairing code), in the same
  window. A running agent's file is never moved: a single-file program keeps reading its own file after it starts.
  The next start deletes the `.new` file. `--no-update` keeps an agent as it is; run from a build (`dotnet run`), it
  never updates. Its version line shows the start of its hash, e.g. `0.2.0 (700a3659)`, on the page too.
- **Finished mapsets open in osu!.** Each `.osz` is kept in `Downloads/TaikoMapper` (never overwriting: "(2)", "(3)"…)
  and opened with whatever opens `.osz` files — osu!lazer and osu!stable register themselves — which imports it.
  `--no-import` turns that off (remembered); the page's download still works either way.
- **Unsigned.** Windows SmartScreen warns the first time (*More info → Run anyway*); the page says so.

## 8.5 Running it locally

```powershell
dotnet run --project src/TaikoMapper.Web                     # http://localhost:5310, open (Development)
```

Open the page, press **Get a pairing code**, then in another terminal:

```powershell
dotnet run --project src/TaikoMapper.Agent -c Release -- --server http://localhost:5310 --pair ABCD-EFGH --model model.dat
```

(`--model`, because a local site has no model unless you put one in its data folder's `model/`.) Afterwards the agent
alone reconnects; `TAIKOMAPPER_AGENT_SETTINGS` points its settings file elsewhere, e.g. to run a second agent.

The site's settings (`appsettings.json`, or environment variables with `__` for `:`):

- `Storage__DataPath` — the data folder: `agents.json` (paired PCs, token hashes only), `keys/` (sign-in cookie keys),
  `jobs/` (songs and `.osz` files while they last), `model/` (`model.dat` + `model.dat.json` for the agents) and
  `downloads/` (`taikomapper-agent.exe`). Default `%LOCALAPPDATA%/TaikoMapper/web`.
- `Storage__KeepJobsMinutes` — how long a job's files are kept (default 60).
- `Access__PasswordHash` — the optional password's hash (above); none: the site is open.
- `Access__ClientAddressHeader` — behind a proxy that reports each visitor's address in a request header, that header's
  name: the sign-in and pairing throttles then count failures per visitor rather than per proxy. Set it only when
  nothing but the proxy can reach the site, since anyone else could forge the header. None by default.

Behind a reverse proxy on the same machine, the site trusts its `X-Forwarded-*` headers (from loopback only); the proxy
should pass WebSockets through for the hubs (`/hubs/`).

## 8.6 Tests

[`TaikoMapper.Web.Tests`](../tests/TaikoMapper.Web.Tests) runs the site in memory with a fake page and a fake agent
connected to the real hubs: a job goes from the page to the PC and its `.osz` back; another browser can't download it
and an unknown PC can't fetch the song; pairing codes work once; forgetting a PC revokes its token; the password, the
one-job limit, the accepted formats, job expiry and the stale-job rule; the model (and only its files) for paired PCs,
the agent download, and the agent the site hands out (its hash, recomputed when it changes, and the file) for paired
PCs only; an analysis from the page to the PC and its report back, kept apart from mapsets, refused
for an older agent and checked for timing set by hand; the maps sent with a song reach the PC (only its own), and too
many, empty or too large ones, or maps for an agent that can't read them, are refused; a job from a link reaches the
PC without a song and takes the names it found (on the page, after a reload, in the download's name), and links that
aren't YouTube ones, come with a song too or go to an agent that can't fetch them are refused. [`TaikoMapper.Agent.Tests`](../tests/TaikoMapper.Agent.Tests)
checks the model cache (downloaded once, replaced when retrained, refused when the download doesn't match its version),
songs from links (named after their video: dashes, Topic channels, Japanese brackets, noise dropped, within the
site's limits; only YouTube videos fetched; AAC made an `.mp3` the mapper decodes), the self-update (nothing downloaded when the site hands out this agent or none, another one downloaded next to it and
copied over it only once it has ended, a download that doesn't match refused, the same options without the used
pairing code),
that kept mapsets never overwrite each other, and the analysis report (a kick track's tempo and onsets, its signals'
sizes, timing set by hand, how the onsets were picked — every one a peak over its bar — the waveform (silence, then
each kick), how the timing was found (tempo windows when detected, drift with a BPM given, nothing with both), and
the names the page reads), and the maps read with it (a taiko map's timing, notes,
rolls and star rating; a map for another mode or a file that isn't one says why, in its place; what a model thinks of a
map goes with it, and a map the model can't read is still compared; its view to three decimals, its ticks under 2% left
out). [`TaikoMapper.Ml.Tests`](../tests/TaikoMapper.Ml.Tests) checks that `MapScorer` scores every note as a
teacher-forced pass with the class weights divided out (against the same pass done by hand), reads a mapper the model
never learned in the generic style, and says nothing of the rolls with a model trained before them.
