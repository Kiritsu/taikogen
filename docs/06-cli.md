# 6. Command line

All functionality is exposed by the `TaikoMapper.Cli` console host. During development run it with:

```pwsh
dotnet run --project src/TaikoMapper.Cli -- <command> [args]
```

or build once (`dotnet build -c Release`) and call the produced `taikomapper` executable directly.

The commands fall into two groups: **audio/timing** tools that need no model, and the **model**
workflow (`dataset → train → generate`).

---

## Audio / timing

### `analyze <audio> [options]`

Decode a song and report its detected timing and rhythm grid.

| Option | Effect |
|--------|--------|
| `--bpm <v>` | override tempo detection |
| `--offset <ms>` | override offset detection (pins a single timing point) |
| `--dump` | also print tempo candidates and an onset-envelope summary |
| `--dump-grid` | also print the quantized rhythm grid |
| `--export <file.json>` | write the grid to JSON for inspection |

Timing is automatic: the BPM is refined (and taken as a whole number when close to one), the offset is
detected, and the song is split into multiple timing points on tempo changes. With `--bpm`, the given BPM is
used exactly and the offset is re-anchored if the grid drifts. The report lists each detected timing point.

### `timing-eval <folder> [--jobs <n>] [--sample <n>]`

Score automatic timing against a folder of maps whose human timing points are the ground truth. Reports,
per map and in aggregate: the offset-phase error at the map's own BPM (absolute, how many are about half a
beat off, and the signed median per audio format — a constant delay shows up there), the detected BPM vs
the map's (same / doubled / halved), and the fully automatic path that generation runs (refined BPM,
offset at that BPM, and timing points made where the map has one vs several). Use it to measure and tune
the detector on real data.

| Option | Effect |
|--------|--------|
| `--jobs <n>` | degree of parallelism (default: all cores) |
| `--sample <n>` | score only `n` sets spread evenly over the folder — the same ones every run, for quick before/after comparisons |

The folder (searched recursively) can hold `.osz` files as downloaded or exported — they are read in place,
nothing to extract — and/or extracted beatmap sets (each `.osu` next to its song). Only taiko-mode maps count.

### `difficulty <map.osu>`

Print the official osu!taiko star rating of an existing beatmap.

---

## Model workflow

### `dataset build <folder> --out <dir> [options]`

Build a training corpus from a folder of taiko beatmaps, searched recursively: `.osz` files as downloaded or
exported (read in place, nothing to extract) and/or extracted sets (each `.osu` next to its song). Writes
one folder per map (`tokens.npy`, `features.npy`, `meta.json`) plus a `manifest.json` and
`authors.json`.

| Option | Effect |
|--------|--------|
| `--out <dir>` | output directory (default `dataset`) |
| `--ticks <n>` | grid resolution in ticks per beat (default 48) |
| `--jobs <n>` | parallelism (default = CPU cores) |

Non-taiko, unreadable, or audio-missing maps are skipped. Each unique audio file is analyzed once.

### `dataset stats <dir> [--min-maps <n>]`

Summarize a built dataset: total examples and authors, a difficulty histogram, and a per-author table
(map count + difficulty range). Authors with fewer than `--min-maps` (default 8) maps are flagged as
thin for style learning.

### `train <dataset-dir> --out <model.dat> [options]`

Train the author-style model on a built dataset (TorchSharp). Writes `model.dat` and a
`model.dat.json` sidecar after every epoch that beats the best so far (lowest loss); a worse epoch is reported
and leaves the file alone, so the file always holds the best model of the run. New models place drum rolls and
swells; a dataset built before they were supported has none, and `train` says so — rebuild it first.

| Option | Effect |
|--------|--------|
| `--out <model.dat>` | model output path |
| `--epochs <n>` | number of training epochs |
| `--window <w>` / `--stride <s>` | window length and stride for slicing long maps |
| `--batch <b>` | batch size |
| `--seed <n>` | RNG seed |
| `--device <d>` | `auto` (default) / `cpu` / `cuda` — see [Devices](#devices) |

### Devices

`train` takes `--device auto|cpu|cuda`. `auto` uses a GPU when one is available, else CPU. Using a GPU
is a **build‑time** choice of native backend (the default build is CPU‑only):

- **NVIDIA (CUDA)** — build with `-p:TorchBackend=cuda`. Override the CUDA package to match your toolkit
  if needed: `-p:TorchCudaPackage=libtorch-cuda-<ver>-<os>-x64 -p:TorchCudaVersion=<ver>`.
- **AMD on Linux (ROCm)** — build with `-p:TorchBackend=none` and provide a ROCm‑built libtorch on the
  native library path. ROCm presents as the CUDA device type, so use `--device cuda`.
- **AMD on Windows — through WSL2.** Windows itself has no path (TorchSharp ships no ROCm or DirectML
  backend), but WSL2 reaches the GPU, so the Linux route above works there:
  1. `wsl --install -d Ubuntu-24.04`, then, from the repository,
     `wsl -d Ubuntu-24.04 -u root -- bash scripts/wsl-rocm/setup.sh`. It installs AMD's ROCm build of the
     libtorch TorchSharp uses, the WSL bridge, and the .NET 10 SDK, and checks the GPU (see the script for the
     versions, and `GFX=` for a GPU other than an RX 7900).
  2. Inside WSL, clone the repository onto the Linux disk, and keep the dataset there too: training reads windows at
     random, which is slow through `/mnt`. Git refuses a repository owned by the Windows user until it is trusted:
     `git config --global --add safe.directory /mnt/d/…/taikogen/.git`, then `git clone /mnt/d/…/taikogen ~/taikogen`.
  3. Build and train:
     ```bash
     source scripts/wsl-rocm/env.sh
     dotnet run --project src/TaikoMapper.Cli -c Release -p:TorchBackend=none -- dataset build /mnt/d/taiko-eval --out ~/dataset
     dotnet run --project src/TaikoMapper.Cli -c Release -p:TorchBackend=none -- train ~/dataset --device cuda --batch 64 --out ~/model.dat
     ```
     then copy `model.dat` + `model.dat.json` back to Windows. The model file is the same as one trained on the CPU.

  On an RX 7900 XTX, a warm epoch runs at 1.4 ms per window at batch 32 and 0.45 ms at batch 128, against 7.7 ms
  on a Ryzen 9 3950X: an epoch of the full corpus (~870k windows) takes ~20 or ~7 minutes instead of ~1.9 hours.
  A bigger batch takes fewer optimizer steps per epoch, so it may need more epochs. Train on the CPU from Windows,
  not in WSL: this ROCm libtorch is far slower on the CPU.

`generate` needs no device: it runs the model in plain C# on the CPU
([`TaikoMapper.Ml.Runtime`](../src/TaikoMapper.Ml.Runtime)), about 17× faster than TorchSharp did for this
one‑tick‑at‑a‑time decoding — a GPU wouldn't speed it up.

### `generate <audio> --model <model.dat> --difficulty <list> [options]`

Generate a **mapset** from audio with a trained model: one difficulty per entry of `--difficulty`, all
in one `.osz`. The audio is analysed once, so every difficulty shares the same timing. Each difficulty
is searched until its official star rating matches its target, and the playability guards apply.

| Option | Effect |
|--------|--------|
| `--model <model.dat>` | **required** — the trained model |
| `--difficulty <list>` | **required** — one target (`5.2`) or a comma‑separated list; each entry is a target or `name=target` (`"Futsuu=2.5,Oni=4.8,6"`). Unnamed entries get the usual taiko name for their stars (Kantan < 2, Futsuu < 2.7, Muzukashii < 4, Oni < 5.3, Inner Oni < 6.5, then Ura Oni) |
| `--title` / `--artist` | song metadata (default: the audio file's name / "Unknown Artist") |
| `--creator` | the mapset's creator name (default "TaikoMapper") |
| `--source` / `--tags` | optional metadata |
| `--author <name>` | generate in this mapper's style; **omit for a generic style** (the average of all authors) |
| `--temp <t>` | sampling temperature (default 0.8) — lower is cleaner, higher is more varied |
| `--dynamics <k>` | how much denser the loud sections get than the quiet ones (default 0.35; 0 = even, up to 2) — see [§5.4](05-generation.md#54-hitting-the-target-difficulty) |
| `--bursts <b>` | more quarter-beat bursts (0.3 more, 0.6 many more, up to 1) or fewer (−0.6, down to −1) than the model plays; default 0 — see [§5.4](05-generation.md#54-hitting-the-target-difficulty) |
| `--seed <n>` | RNG seed (generation is deterministic given the seed; every difficulty uses it) |
| `--out <path>` | output path; `.osz` (default, imports into osu!lazer) or `.osu` for a bare map (one difficulty only) |
| `--bpm <v>` / `--offset <ms>` | override automatic timing |

The `.osz` holds the audio (as `audio.<ext>`) and one `Artist - Title (Creator) [Difficulty].osu` per
difficulty. Progress is printed as it goes (one line per search attempt).

Example:

```pwsh
dotnet run --project src/TaikoMapper.Cli -- generate song.mp3 --model model.dat --difficulty "Futsuu=2.5,Oni=4.8,6.5" --title "Song" --artist "Band" --creator "Me"
dotnet run --project src/TaikoMapper.Cli -- generate song.mp3 --model model.dat --author grumd --difficulty 6 --out map.osz   # one difficulty, grumd's style
```
