# 5. Generation

Generation takes a song, a trained model, an author (or none), one or more target difficulties, and a
seed, and writes a **mapset** — one difficulty per target, in one `.osz`. It's orchestrated by
[`StyleGenerator.GenerateMapset`](../src/TaikoMapper.Ml/Inference/StyleGenerator.cs), which reports its
progress (analysing, each search attempt, each finished difficulty) as it goes.

## 5.1 Analyze once, decode many

The audio analysis from [docs/02](02-audio-analysis.md) is the expensive part, and it doesn't depend on
the difficulty. So the generator runs it **once** up front, producing the timing segments, the token
grid, the per-tick features, and the tick times. Everything after — several decodes per difficulty
(see difficulty targeting below), for every difficulty — only re-runs the cheap parts. Because all
difficulties come from the one analysis, **they share the same timing**, as a mapset should.

## 5.2 Autoregressive decoding

Generation runs the trained model in **plain C#**
([`StyleModelRuntime`](../src/TaikoMapper.Ml.Runtime/StyleModelRuntime.cs)), not TorchSharp: it reads the
`model.dat` TorchSharp wrote and does the same forward pass, with tests checking it gives the same
outputs and the same sampled tokens. Decoding one tick at a time is dominated by per-call overhead in
TorchSharp, so the plain version is about 17× faster (a 3‑minute song decodes in ~0.3 s), needs no native
library, and also runs in WebAssembly.

With features in hand, the model writes tokens left to right:

1. start with a "start-of-sequence" previous token;
2. at each tick, run one GRU step on `(features[tick], style, previousToken)`, carrying the hidden
   state forward;
3. turn the output logits into probabilities, scaled by a **temperature**, and **sample** one token;
4. feed that token back in as the previous token for the next tick.

Sampling (rather than always taking the most likely token) gives the map variety; **temperature**
controls how adventurous it is — low is conservative and clean, high is more varied. All sampling draws
from a single **seeded** RNG, so a given `(audio, model, author, difficulty, temperature, seed)`
reproduces the exact same map. The **style** is the chosen author's embedding, or the generic centroid
when no author is given.

## 5.3 Playability guards

A model can occasionally emit something physically unplayable. A safety net
([`PlayabilityGuard`](../src/TaikoMapper.Ml/Inference/PlayabilityGuard.cs)) cleans the token sequence before it
becomes a chart:

- **Rate cap** — drops any note that lands sooner than a single hand could hit (a minimum gap between
  consecutive notes), so there are no impossible walls.
- **Mono-streak cap** — once one color has run for too long, the next note's color is flipped, so the
  player isn't forced onto one hand indefinitely (hand balance).

The guards are generous — they only intervene on genuine violations, leaving everything within human
limits as the model wrote it.

## 5.4 Hitting the target difficulty

The model only *conditions* on a target difficulty (feature #7) — it doesn't guarantee its output lands
there. Asking for 6★ might produce a 7★ map. So generation **closes the loop**: it binary-searches the
conditioning value until the decoded map's **official** star rating matches the request.

```
search the conditioning c in [0,1] so that  StarRating(decode(c))  ≈  requested difficulty
```

Each step sets the `target_difficulty` feature column to a candidate value, re-decodes (with guards),
builds the chart, and asks osu!'s real `TaikoDifficultyCalculator` for the rating — exactly the value a
player would see. Because the model tends to overshoot, the search settles on a *lower* conditioning
than the nominal one, and the delivered map lands on target. If a difficulty is unreachable for a song,
it returns the closest it can get. The search is the pure, tested
`StyleGenerator.SearchConditioning`; the audio is analyzed once, so only the decode repeats per step.

Every difficulty's search starts at the same conditioning values (0.5, 0.25, …), and with the same seed
a conditioning value always decodes to the same chart — so the attempts are **cached per mapset**: each
value is decoded and rated once, however many difficulties try it.

**Easy targets on fast songs: thinning.** Even at its lowest conditioning the model still places a note
on most strong onsets, so on a very fast song (≈280 BPM) its easiest output can be ~3.5★ — too hard for a
Kantan or Futsuu. When the conditioning search can't get low enough, the generator removes notes from
that easiest output instead ([`NoteThinner`](../src/TaikoMapper.Ml/Inference/NoteThinner.cs)):

- notes are taken **strongest position first** — downbeats, then half-bars, beats, half-beats… (finishers,
  then louder onsets, first within a level) — so what remains sits on the beat structure;
- a note is kept only if no kept note is closer than a **minimum gap**; searching that gap moves the
  rating in coarse steps (a note every beat, every two beats, every bar…);
- when the target falls between two steps, a final search keeps the denser step's strongest notes up to
  a **note budget**, filling in between (e.g. a mix of 1- and 2-beat gaps).

On a 286 BPM song this turns targets of 1.6 / 2.0 / 2.5 / 3.0★ into 1.53 / 2.20 / 2.52 / 2.97★, with
regular rhythms — mostly 2-beat gaps for the Kantan, 1- and 2-beat gaps for the Futsuu. The summary line
says when a difficulty was thinned.

## 5.5 Writing the mapset

Each difficulty's chart is handed to [`TaikoBeatmapBuilder`](../src/TaikoMapper.Beatmap/Conversion/TaikoBeatmapBuilder.cs),
which builds an osu! `Beatmap`: one uninherited timing point per timing segment, a hit object per note,
and the mapset's metadata (title, artist, creator, source, tags). Color and finisher-size are encoded the
way osu!'s taiko ruleset reads them (via the hit's sample flags), so the map imports correctly.

[`MapsetPackager`](../src/TaikoMapper.Beatmap/IO/MapsetPackager.cs) serializes every difficulty with the
osu! library's own encoder and zips them with the audio into one **`.osz`** — the audio as `audio.<ext>`,
each difficulty as `Artist - Title (Creator) [Difficulty].osu` — which imports straight into osu!lazer.
Difficulties without a name get the usual taiko name for their target
([`TaikoDifficultyNames`](../src/TaikoMapper.Ml/Inference/TaikoDifficultyNames.cs): Kantan, Futsuu,
Muzukashii, Oni, Inner Oni, Ura Oni). Passing a `.osu` path instead writes one bare difficulty. Because
each star rating was computed during targeting, the achieved values are reported and are exactly what the
game will show.
