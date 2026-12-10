# 8. The website and the agent

The website lets friends make mapsets without the command line: drop a song, fill in the metadata, list the
difficulties, press **Generate**, download the `.osz`. It can also **analyse a song** (8.3): show its tempo, beat grid,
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
   the job's folder and sends the agent `Assign`.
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
- **the spectrum**, 16 bands from the lowest up, each on its own scale, so a kick, a snare and a hi-hat read apart;
- **the onset strength** (spectral flux), the curve the onsets are picked from;
- **the onsets**, each where it snapped to the grid and coloured by its divisor, in the osu! editor's colours (1/1, 1/2,
  1/4, 1/8, 1/16; 1/3, 1/6, 1/12), sized by strength, with a line back to where it was heard when that's off its tick;
- **the beat grid** behind them: bars (numbered), then beats, then finer divisors as you zoom in, and each timing
  section's start with its BPM.

Scrolling zooms from the whole song down to a few beats; dragging moves, clicking seeks, and the playhead follows while
playing. **Beat clicks** (a click every beat, higher on bars) and **onset clicks** (a tick on every snapped onset, at its
tick) play with the song through Web Audio, so a wrong tempo or offset is heard at once; the song and each kind of click
have their own volume (remembered by the browser), and **speed** plays it at ¾, ½ or ¼.
Below are the detected tempo and offset, half and double the tempo to try (detection's usual mistakes), the onsets'
count and how they snapped. Setting the BPM or offset by hand and pressing **Analyse again** shows the grid it would
give. An older agent, without `analysis` in its `AgentInfo.Features`, is told to update.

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
and the agent download; an analysis from the page to the PC and its report back, kept apart from mapsets, refused
for an older agent and checked for timing set by hand. [`TaikoMapper.Agent.Tests`](../tests/TaikoMapper.Agent.Tests)
checks the model cache (downloaded once, replaced when retrained, refused when the download doesn't match its version),
that kept mapsets never overwrite each other, and the analysis report (a kick track's tempo and onsets, its signals'
sizes, timing set by hand, and the names the page reads).
