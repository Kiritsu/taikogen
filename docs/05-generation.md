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
3. turn the output logits into probabilities, scaled by a **temperature**, and **sample** one token —
   among those that may follow the previous one: a roll's start must be followed by its hold, and a hold
   may only continue a roll of its own kind, so every drum roll and swell comes out whole; and among those
   allowed on this tick: a swell only over calm audio (below);
4. feed that token back in as the previous token for the next tick.

Sampling (rather than always taking the most likely token) gives the map variety; **temperature**
controls how adventurous it is — low is conservative and clean, high is more varied. A drum roll's start is
the exception (and swells, below): each tick first draws whether one starts, at the corpus's rate, and only the other tokens are
sharpened by the temperature ([`TaikoTokens.Unsharpened`](../src/TaikoMapper.Ml/Representation/TaikoToken.cs)). A
drum roll could start on any of many ticks, each with a tiny probability, and a temperature below 1 shrinks tiny
probabilities far more than large ones: at the default 0.8, drum rolls had all but vanished (0.26 a map, against
0.66 in human maps of the same songs). The draw uses the model's probability with training's class weights divided
back out, since the weighted loss taught it to overstate placed tokens 5× ([docs/04](04-model-and-training.md)),
damped ×0.45: even so corrected, maps started rolls about three times as often as human maps, at every difficulty.
Damped, 32 songs' generated maps started 0.71 drum rolls each, against 0.66 in their human maps. That was model-v4;
each model now carries its own rates ([below](#each-models-own-rates)).
All sampling draws
from a single **seeded** RNG, so a given `(audio, model, author, difficulty, temperature, seed)`
reproduces the exact same map. The **style** is the chosen author's embedding, or the generic centroid
when no author is given.

**Swells only where the song rests.** A player can finish a swell long before it ends (it is done once hit enough
times), so a swell over a stretch with a rhythm leaves a hole with nothing to play while the song goes on. Human
mappers put swells before or after a phrase, in a break, at the end; the model put them anywhere: in its maps of 32
songs, 82% of swell beats lay where the human map of the same song (nearest star rating) has notes at half its usual
density or more. So the decoder only lets a swell start or go on over **calm** audio
([`SwellMask`](../src/TaikoMapper.Ml/Inference/SwellMask.cs)): where the onset strength averaged over ±½ beat is
below 0.6× the song's mean. Of the signals on hand, it best tells where human maps have notes (loudness and onset
counts do worse): on 111 human maps it was below 0.6 on 11% of the ticks next to a note, and on 53% of those inside
gaps of 2+ beats. A swell ends ½ beat before the music picks up, and only starts where it can last ½ beat, so a short
one still fits a pocket of calm. This is a per-tick mask on sampling, not a cleanup afterwards: where a swell may not
be, the model writes what it would have instead, usually the rhythm, rather than the hole a deleted swell would
leave. A swell's start and hold are also drawn at the model's own rate rather than sharpened: the temperature made the
hold stickier (a tenth of swells over calm audio ran 31+ beats), and with most of its swell spots masked off, starts
are drawn ×1.7 ([`TaikoTokens.SwellBoost`](../src/TaikoMapper.Ml/Representation/TaikoToken.cs)) to keep about as many
swells as before. Measured with model-v4 at 2.5, 4.5 and 6★ (generic style, seed 1), on the 32 songs the mask was
tuned on and on 24 others:

| | swells per map | median length (beats) | swell beats over a human's rhythm | mean \|stars − target\| |
|---|---|---|---|---|
| 32 songs, human maps | 1.95 | 2.5 | 8% (against another difficulty of the set) | |
| before | 0.78 | 6.5 | 82% | 0.224 |
| after | 1.14 | 4.0 | 6.5% | 0.202 |
| 24 other songs, human maps | 2.36 | 4.0 | 3% (against another difficulty of the set) | |
| before | 1.19 | 7.0 | 63% | 0.208 |
| after | 1.10 | 4.0 | 19% | 0.210 |

With seed 2 on the 32 songs, 60% → 6%. What remains is mostly quiet passages that a human still maps: a soft rhythm
and a rest look alike to onset strength.

<a id="each-models-own-rates"></a>**Each model's own rates.** How many drum rolls, swells and finishers a model's maps
get is not the same from one training run to the next, even on the same data. model-v5 was trained like model-v4, on
the corpus rebuilt with the fixed MP3 decoder (the two datasets hold the same tokens to within 0.2%). On human maps it
puts the same odds on a roll start as v4 (307 expected in 400 maps, against 316 there and 361 for v4). Yet at v4's
rates its own maps started a third as many drum rolls as v4's, twice the swells, and 15% finishers at 2.5★.
So the rates live in the model's `.json` sidecar
([`ModelConfig`](../src/TaikoMapper.Ml/Model/StyleModelIO.cs)), as curves over the difficulty's target stars:

- `DrumRollRate`: what the unsharpened draw multiplies a drum-roll start's probability by;
- `SwellRate`: the same for a swell start;
- `FinisherRate`: what the temperature draw multiplies a big don's or kat's probability by.

Each curve is a list of `{"Stars": …, "Factor": …}` points, log-linear between them and flat beyond the first and the
last. A sidecar without them gets model-v4's rates: ×0.45, ×1.7 and ×1, at every difficulty.

To fit a model, generate the 32 songs at 2.5, 4.5 and 6★, then scale each factor by how far its rate lands from the
human maps at that rating. The corpus's half-star bands around those ratings (15,969 maps) have finishers on 6.8%,
4.95% and 3.85% of hits, 0.47, 0.62 and 0.65 drum rolls a map, and 1.08, 1.43 and 2.10 swells. Roll counts grow
faster than their factor (about to the power 1.5, as the swells they crowd out give way), so step a roll factor by
that power's root. Give each song its own seed, and average a few seed sets. With one seed for every song, every map
reads the same random draws tick by tick, and most songs rest in the same place, at the start. One draw then decides
roll or swell for nearly all of them: model-v4 went from 0.73 drum rolls and 1.29 swells a map at seed 1 to 1.35 and
0.68 at seed 2.

model-v5's fitted rates: drum rolls ×1.6, ×1.33 and ×1.19; swells ×1.2, ×1.2 and ×1.63; finishers ×0.53, ×0.8 and ×1.2
(at 2.5, 4.5 and 6★). Measured on the 32 songs, generic style, song *k* of seed set *j* with seed 100·*j* + *k*, three
sets (288 maps each, 2.5 / 4.5 / 6★):

| | finishers | drum rolls per map | swells per map | mean \|stars − target\| |
|---|---|---|---|---|
| corpus human maps | 6.8% / 4.95% / 3.85% | 0.47 / 0.62 / 0.65 | 1.08 / 1.43 / 2.10 | |
| model-v4 | 4.9% / 3.0% / 2.0% | 0.35 / 0.49 / 0.41 | 0.65 / 0.96 / 1.14 | 0.188 |
| model-v5 at v4's rates | 15.3% / 6.9% / 3.1% | 0.12 / 0.14 / 0.15 | 1.62 / 2.00 / 2.20 | 0.176 |
| model-v5, fitted | 6.9% / 5.0% / 4.1% | 0.56 / 0.61 / 0.55 | 1.09 / 1.47 / 2.20 | 0.171 |

Between seed sets, model-v5's drum rolls still ranged from 0.48 to 0.74 a map.

## 5.3 Playability guards

A model can occasionally emit something physically unplayable. A safety net
([`PlayabilityGuard`](../src/TaikoMapper.Ml/Inference/PlayabilityGuard.cs)) cleans the token sequence before it
becomes a chart:

- **Rate cap** — drops any note that lands sooner than a single hand could hit (a minimum gap between
  consecutive notes), so there are no impossible walls.
- **Mono-streak cap** — once one color has run for too long, the next note's color is flipped, so the
  player isn't forced onto one hand indefinitely (hand balance).

A drum roll or swell counts as a note at its start (one that starts too soon is dropped whole) and keeps the
hands busy to its end, so the next note keeps the same gap from its end; it also ends any mono streak.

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

**Following the song's sections.** Trained with one target per map, the model spreads its notes too evenly:
its only sense of a section is `local_density`, an onset count, and the note density of human maps doesn't
follow onset counts (correlation −0.20 over 4-bar windows of 79 songs) — it follows **loudness** (0.71). So
the conditioning isn't one value for the whole song: each tick gets c × e^(k·z), where z is how loud the
song is within ±4 s of it, as a z-score over the song clipped to ±2, and k is `--dynamics` (0.35 by
default). The search above still moves c, so the star rating lands where it did. Measured against the
human map at the same rating on those 79 songs:

| `--dynamics` | variation of 4-bar density (human: 0.318) | follows the human's sections (correlation) |
|---|---|---|
| 0 | 0.195 | 0.30 |
| 0.15 | 0.232 | 0.47 |
| 0.35 | 0.307 | 0.56 |
| 0.5 | 0.357 | 0.58 |

(Variation is the coefficient of variation; both columns are medians over the songs.)

**Easy targets on fast songs: thinning.** Even at its lowest conditioning the model still places a note
on most strong onsets, so on a very fast song (≈280 BPM) its easiest output can be ~3.5★ — too hard for a
Kantan or Futsuu. When the conditioning search can't get low enough, the generator removes notes from
that easiest output instead ([`NoteThinner`](../src/TaikoMapper.Ml/Inference/NoteThinner.cs)):

- notes are taken **strongest position first** — downbeats, then half-bars, beats, half-beats… (finishers,
  then louder onsets, first within a level) — so what remains sits on the beat structure;
- a note is kept only if no kept note is closer than a **minimum gap**; searching that gap moves the
  rating in coarse steps (a note every beat, every two beats, every bar…);
- when the target falls between two steps, a final search keeps the denser step's strongest notes up to
  a **note budget**, filling in between (e.g. a mix of 1- and 2-beat gaps);
- drum rolls and swells stay (easy difficulties have them too), and notes keep the minimum gap from them.

On a 286 BPM song this turns targets of 1.6 / 2.0 / 2.5 / 3.0★ into 1.53 / 2.20 / 2.52 / 2.97★, with
regular rhythms — mostly 2-beat gaps for the Kantan, 1- and 2-beat gaps for the Futsuu. The summary line
says when a difficulty was thinned.

**Streams.** On a busy song the model keeps placing notes for bars on end: 1/4 streams of up to 185 notes in
5–6★ maps, and unbroken 1/2 rhythms of 50–80 notes even around 3★. The official rating barely counts their
length, so the search doesn't avoid them. Human maps play bursts with rests in between: their 1/4 runs are
mostly 3, 5 or 7 notes, start and end on a beat or half beat (96–98%), and are followed by a 1/2 rest (90%).
So every attempt has its runs limited before it is rated
([`StreamBreaker`](../src/TaikoMapper.Ml/Inference/StreamBreaker.cs)), by limits taken from 568 human maps
at the target rating (`StreamLimits.For`):

- a run (notes each at most 1/4 beat apart, then at most 1/2 beat apart) up to the **longest** a typical
  human map of that rating plays is left as the model wrote it — 1/4 runs: none under 2.4★, 9 notes at
  4.75★, 17 at 5.75★; 1/2 runs: 5 at 2★, 43 at 4.75★, 103 at 5.75★;
- a longer one is cut. A cut removes just enough notes to open a rest — in a 1/4 stream, one — and spares
  finishers.

**Where** to cut comes from the model itself. As it decodes, the runtime reports at every tick how likely the
model thought a rest was there (`StyleDecoder.Decode`'s `restProbability`), given the song and the notes so far.
That knows far better than the song's onsets where a human rests: in the 1/4 streams of 120 human sets, a 1/4
off-beat the mapper left empty had the higher probability in 72% of pairs with one they played (with the stream's
rests filled in, as the generator sees it; 77% with the human's own notes), against 59% for the onset strength.

**How long** the pieces are differs by run:

- a long **1/4 run** is cut into bursts whose lengths are drawn from the human mix — in the busy stretches of
  1,009 songs' maps, 3 notes 46%, 5 21%, 2 14%, 7 7%, 9 3%, about the same from 3★ to 8★ — and seldom the same
  length twice in a row (half as likely), with each cut drawn toward where the model expected a rest more than
  usual. The cuts are sampled, seeded, from those together (forward filtering, backward sampling), so the bursts
  follow the song and vary like it does. An earlier version took the single best cut with a target burst length,
  and turned every long stream into the same bursts over and over — 5 notes at 6★, 7 at 7.5★, 9 at 8.5★;
- a long **1/2 run**, a whole section of a hard map, is cut into phrases of about human length (21 notes at
  4.75★, the 90th percentile), with as few cuts as that allows, each where the model most expected a rest and so
  the phrases start on a beat.

On the uncut output of 32 songs, in the 1/4 streams the cutting acts on:

| | 6★ | 7.5★ | 8.5★ | human maps |
|---|---|---|---|---|
| most common burst (share) | 3 notes (47%) | 3 (42%) | 3 (33%) | 3 (46%) |
| a burst as long as the one before | 25% | 22% | 16% | 33% |
| streams with 6+ same-length bursts in a row | 2% | 1% | 0% | — |
| cut where the model expected a rest more than at a kept off-beat | 75% | 73% | 75% | — |
| single best cut instead: most common burst, repeats | 5 notes (83%), 76% | 7 (64%), 56% | 9 (53%), 38% | |

In the finished maps (below), the share of 6★ maps with six or more same-length bursts in a row fell from 76% to
30% (human maps at 5–6.5★: 9–17%), and from 23% to none at 4.5★.

The search makes up for the removed notes with more elsewhere. On 32 songs × 2.5 / 4.5 / 6★ (seed 1):

| | longest 1/4 run per map (median, max) | share of notes in 1/4 runs of 2–5 / 6–9 / 10+ notes (5–6.5★) | mean star error |
|---|---|---|---|
| before | 3.5–5★: 7, 171 · 5–6.5★: 63, 185 | 26% / 8% / 34% | 0.22 |
| after | 3.5–5★: 7, 7 · 5–6.5★: 21, 21 | 38% / 15% / 21% | 0.19 |
| human maps | 3.5–5★: 5, 63 · 5–6.5★: 23, 116 | 38% / 11% / 19% | — |

`GenerationOptions.BreakStreams` turns it off.

**Bursts: more or fewer.** How bursty a map is, is a matter of taste: some mappers play a busy song in quarter-beat
bursts, others in half beats. At Oni, Hivie's map of Kobaryo's "Tool-Assisted Speedcore (TQBF Frame Advance RMX)" has
34% of its gaps at a quarter beat; the generic style's, 21% (mean of six seeds). `--bursts` (`GenerationOptions.Bursts`,
the site's **Bursts** setting) moves that, using what the model itself found likely as it decoded
([`BurstFiller`](../src/TaikoMapper.Ml/Inference/BurstFiller.cs), from the decoder's per-tick probabilities):

- **more** (0 to 1): an empty quarter off-beat between two notes half a beat apart may take a note, turning "x · x"
  into a three-note burst. Of those off-beats, the given share where the model gave a rest the least chance get the
  hit (don or kat) it found likelier there;
- **fewer** (0 to −1): a note on a quarter off-beat between two notes a quarter beat away may go. Of those notes, the
  given share where the model gave a rest the most chance are removed; finishers stay.

It runs on every attempt before the streams are cut, so the search still hits the target, with fewer notes
elsewhere. That moves the conditioning — more bursts lower it, fewer raise it — and with it the model's finishers:
playing as for an easier map, it places more. At first, on the maps below, finishers went from 4.5% of hits to 6.2%
with 0.3 and 6.5% with 0.6; on the Kobaryo Oni (seed 0), from 7% to 12% and 14%. So a difficulty asked for more or
fewer bursts is searched without them too, and its chart gets back that chart's share of finishers
([`FinisherShare`](../src/TaikoMapper.Ml/Inference/FinisherShare.cs)): the finishers the model found least likely to be
big are made small, or, when there are too few, the small hits it found likeliest to be big are made big. The rhythm
stays. The second search reuses the first one's decodes where they meet: a mapset of three difficulties of the Kobaryo
song took 12 s instead of 10.

At the star ratings of 21 human maps of 4–6★ (40 corpus sets, generic style, each set's own seed):

| `--bursts` | notes in 1/4 runs of 3+ | 1/4 runs of 5+ per map | finishers | mean star error |
|---|---|---|---|---|
| −1 | 8% | 5.2 | 5.4% | 0.25 |
| −0.6 (the site's fewer) | 32% | 22.2 | 5.1% | 0.18 |
| 0 (the model) | 58% | 57.4 | 4.8% | 0.14 |
| 0.3 (more) | 66% | 66.0 | 4.6% | 0.17 |
| 0.6 (many more) | 71% | 73.4 | 4.6% | 0.17 |
| human maps | 51% | 31.3 | 4.9% | — |

On the Kobaryo Oni, mean of six seeds:

| `--bursts` | quarter-beat gaps (by seed) | half-beat gaps | 1/4 runs of 5+ | finishers |
|---|---|---|---|---|
| −0.6 | 15.8% (12–20%) | 72.6% | 12 | 9.5% |
| 0 | 21.4% (16–32%) | 64.2% | 16 | 9.5% |
| 0.3 | 29.9% (28–31%) | 38.4% | 42 | 9.5% |
| 0.6 | 41.8% (25–50%) | 16.8% | 69 | 9.5% |
| Hivie's map | 33.7% | 52.1% | | 1.9% |

Each seed keeps its own share of finishers at every setting. That the model gives this song five times Hivie's share
is its own doing, with or without bursts.

Making a note a quarter beat after the last one likelier *while* decoding was tried first. Over the corpus it moved the
share (44% at ¼× the odds, 61% at 4×), but on one song the seed mattered more than the setting: each decode settles
into a sparse texture or a bursty one, and the bias only changed which.

## 5.5 Writing the mapset

Each difficulty's chart is handed to [`TaikoBeatmapBuilder`](../src/TaikoMapper.Beatmap/Conversion/TaikoBeatmapBuilder.cs),
which builds an osu! `Beatmap`: one uninherited timing point per timing segment, a hit object per note,
a `DrumRoll` or `Swell` per roll, and the mapset's metadata (title, artist, creator, source, tags). Color and finisher-size are encoded the
way osu!'s taiko ruleset reads them (via the hit's sample flags), so the map imports correctly.

**Difficulty settings.** Each difficulty is written with the OD ("Accuracy"), HP drain and slider multiplier (the base
scroll speed) human maps of its target rating have
([`SettingsByStars`](../src/TaikoMapper.Ml/Inference/SettingsByStars.cs),
[`DifficultySettings`](../src/TaikoMapper.Beatmap/Conversion/DifficultySettings.cs)), where they used to keep osu!'s
defaults (OD 5, HP 5, 1.4) at every rating. The curves are fitted on the corpus's 15,974 taiko maps rated by the pinned
calculator: the median and mean of each half star, smoothed and made monotonic, then rounded to halves as human maps
have them (74% of their ODs are whole, 20% halves):

| stars | 1 | 1.5 | 2.5 | 3.6 | 4.8 | 6 | 7 | 8 | 9 | 10 |
|---|---|---|---|---|---|---|---|---|---|---|
| OD | 3 | 3.5 | 4 | 5 | 6 | 6.5 | 7 | 7.5 | 8 | 9 |
| HP | 8 | 8 | 7 | 6 | 6 | 6 | 5.5 | 5 | 4.5 | 4 |

The slider multiplier stays 1.4: 89% of the corpus uses it, and with one scroll speed throughout the rating doesn't
depend on it. Per-author offsets were tried: fitted on 80% of the sets, they moved the error on the other 20% from
0.373 to 0.371 for OD and 0.678 to 0.65 for HP, too little for a table per model (a map's creator is its set's host, so
guest difficulties blur them). The star rating moves with OD only, and a little (on the corpus: +0.007 stars on average
at OD 7, +0.02 at OD 8, +0.04 at OD 9, at most +0.27 on a 10.5-star map; HP never; on model-v5's maps of six songs:
+0.000 at 2.5 stars, +0.002 at 4.8, +0.019 at 7, +0.055 at 9, at most +0.13), so every attempt of the difficulty
search (5.4) is rated with its settings and the target is met as written. The site shows each finished
difficulty's OD and HP.

[`MapsetPackager`](../src/TaikoMapper.Beatmap/IO/MapsetPackager.cs) serializes every difficulty with the
osu! library's own encoder and zips them with the audio into one **`.osz`** — the audio as `audio.<ext>`,
each difficulty as `Artist - Title (Creator) [Difficulty].osu` — which imports straight into osu!lazer.
Difficulties without a name get the usual taiko name for their target
([`TaikoDifficultyNames`](../src/TaikoMapper.Ml/Inference/TaikoDifficultyNames.cs): Kantan, Futsuu,
Muzukashii, Oni, Inner Oni, Ura Oni). Passing a `.osu` path instead writes one bare difficulty. Because
each star rating was computed during targeting, the achieved values are reported and are exactly what the
game will show.
