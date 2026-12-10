# Glossary

**Onset** — the start of a note-like sound (a drum hit, a plucked note, a vocal syllable). What we map
notes to.

**Onset envelope / onset detection function** — a per-frame signal that spikes where onsets occur. Here
it's the spectral flux.

**Spectral flux** — frame-to-frame increase in spectral energy, summed over frequency bins. Rises when
new energy appears, so it marks onsets.

**FFT (Fast Fourier Transform)** — decomposes a short slice of audio into how much energy sits at each
frequency. Computed per frame.

**Frame / hop** — the (overlapping) analysis window and how far it advances each step. Onset detection
uses a narrow window (~512 samples) to resolve fast bursts; tempo/offset use a wider one (~1024) that
averages out sub-beats.

**Spectral band** — energy summed over a range of frequencies. Six log-spaced bands (bass → treble)
form a coarse description of timbre over time, used as model features.

**Tempo / BPM** — the beat rate (beats per minute).

**Autocorrelation** — how well a signal lines up with a time-shifted copy of itself; its peak lag gives
the beat period and so the tempo.

**Octave error** — mistaking a tempo for half or double its true value (they correlate too). Resolved
with a tempo prior (and by estimating tempo on a wider-window onset function that averages out sub-beats);
a faster octave must correlate better to win, since doubling is the common mistake on real songs.

**Off-beat lock** — an offset half a beat from the true one, when hi-hats or snares outweigh the beat in
the onset function. Resolved by preferring the phase where the low-band (kick) attacks land.

**BPM refinement** — correcting a coarse tempo estimate by measuring the beat‑phase drift across the whole
song: a linear drift is exactly a BPM error, and its slope gives a precise correction so the grid stays
aligned end to end.

**Offset** — the time of the first beat; equivalently the beat **phase** that best aligns the grid to
the music.

**Drift** — a slightly-wrong BPM accumulating phase error over a song, so the grid slides out of sync.
Removed by refining the BPM; re-anchoring the offset remains only for a BPM given by hand.

**Timing segment / timing point** — a (start time, BPM) region. One osu! uninherited timing point. A
song may have several (from tempo changes, or drift re-anchoring under a hand-given BPM).

**Beat divisor / subdivision** — a simple fraction of a beat (1/1, 1/2, 1/3, 1/4, 1/6, 1/8, 1/12,
1/16) that notes sit on.

**Quantization** — snapping a detected onset to the nearest beat subdivision.

**Tick / ticks-per-beat** — the integer grid the map sits on. 48 ticks per beat — the smallest number
that puts every supported subdivision on a whole tick.

**Rhythm grid** — the analysis output: the timing segments plus the quantized onsets.

**Don / kat / finisher** — taiko note types. Don = red (center), kat = blue (rim); each has a large
"finisher" variant.

**Drum roll / swell** — the held objects: a drum roll (yellow bar) is hit as often as you like until it ends; a
swell (spinner, denden) needs a set number of alternating hits. Each is a start token and one hold token per
tick to its end, so the tokens are `None`, the four hits, `DrumRoll`, `LargeDrumRoll`, `Swell`, `RollHold`,
`SwellHold`.

**Token grid** — the per-tick timeline spanning all timing segments; converts a global tick index to a
time and back.

**Feature vector** — the 15 numbers the model reads per tick (onset strength, wide and fine local
density, metrical position, target difficulty, local intensity, six spectral bands).

**Author embedding** — a learned vector per mapper, capturing their style; added in at every tick.

**Generic style / centroid** — the mean of all author embeddings, used to generate without a specific
author.

**GRU (gated recurrent unit)** — the recurrent layer that gives the model left-to-right context.

**Autoregressive** — generating one token at a time, feeding each emitted token back in as input to the
next step.

**Teacher forcing** — during training, feeding the ground-truth previous token (not the model's own) so
it learns one-step-ahead prediction.

**Temperature** — a knob on sampling randomness. Lower = more conservative/clean, higher = more varied.

**Conditioning (target difficulty)** — the difficulty value fed to the model as a feature. Generation
searches it to hit the requested rating.

**Difficulty targeting** — binary-searching the conditioning so the decoded map's official star rating
matches the request.

**Star rating** — osu!'s official difficulty value, from `TaikoDifficultyCalculator`. Always the real
value, never a heuristic.

**Playability guard** — a post-decode pass that caps the note rate and breaks runaway single-color
streaks so the map stays humanly playable.

**Stream** — notes in a row each at most 1/4 beat apart. **Stream breaking** cuts runs longer than a human
map of the target rating plays (1/4 runs, and 1/2 runs too) into shorter ones, where the model expected a rest:
1/4 runs into bursts of varied human lengths.

**Thinning** — removing the model's weakest notes (by position in the bar, then loudness) to reach an
easy target the model alone overshoots; controlled by a minimum gap between notes and a note budget.

**Window / stride** — the fixed length a long map is sliced into for training, and how far each slice
advances.

**`.osu` / `.osz`** — an osu! beatmap file (one difficulty), and a zip of a mapset's difficulties plus
their audio (imports directly into osu!lazer).

**Mapset** — the difficulties made for one song, sharing its audio, metadata and timing. Taiko
difficulties are usually named Kantan, Futsuu, Muzukashii, Oni, Inner Oni and Ura Oni, from easiest up.

**Runtime (plain-C# model)** — `TaikoMapper.Ml.Runtime`: runs the trained weights without TorchSharp,
for generation (natively or in WebAssembly).
