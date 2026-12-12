# 2. Audio analysis

This step turns a raw audio file into a **rhythm grid**: the song's timing, plus a list of onsets
snapped to a beat grid. It's the foundation everything else stands on — if the timing is wrong, the
map plays out of sync no matter how good the note choices are. All of it lives in
[`TaikoMapper.Audio`](../src/TaikoMapper.Audio).

## 2.1 Decoding to mono PCM

Audio on disk is compressed (MP3, Ogg Vorbis) or packed (WAV). The first step
([`AudioDecoder`](../src/TaikoMapper.Audio/Decoding/AudioDecoder.cs)) decodes it to a flat array of floating-point
**samples** — amplitude over time — and downmixes to a single (mono) channel resampled to 44.1 kHz.
WAV is read with NAudio, MP3 with NLayer, Ogg with NVorbis.

An MP3 is a chain of **frames**, each 1,152 samples (24–26 ms). Losing one moves everything after it a
frame earlier, so the song drifts against its beat grid. NLayer's own file reader does exactly that,
silently: its bit reservoir (an 8 KiB ring of frame data that later frames borrow from) takes "just
wrapped around" for "empty". The frame after that point decodes to nothing and is skipped. Constant-bitrate
48 kHz files lose a frame every 2,048 frames (~49 s); 44.1 kHz files lose one here and there. So
[`Mp3FrameScanner`](../src/TaikoMapper.Audio/Decoding/Mp3FrameScanner.cs) finds the frames itself, skipping
tags and the encoder's info frame like NLayer does, so songs still start on the same sample. Then
[`Mp3Decoder`](../src/TaikoMapper.Audio/Decoding/Mp3Decoder.cs) feeds them one by one to NLayer's frame
decoder. Before a frame that would hit the wrap, it resets the decoder and replays the few frames before,
which restores its state exactly. Every frame comes out as its own length of audio; one that is damaged
becomes silence of that length. The result matches BASS, osu!'s audio engine, to rounding, apart from the
start padding below.

One subtlety matters for timing: MP3 and Ogg encoders prepend a small amount of silent **decoder
padding**, so a naively decoded compressed file is a few tens of milliseconds late relative to what
osu! plays. The decoder trims a fixed delay per format (measured against human-timed osu! maps with
`timing-eval`) so detected onsets line up with the game; WAV and synthetic signals are untouched. Ogg is
trimmed 23 ms. MP3 depends on the file: one whose first frame carries a LAME/ffmpeg encoder tag (the
Xing/Info header) is trimmed 46 ms, one without it 22 ms — with one value for both, the untagged fifth of
the MP3s came out 25 ms early.

The result is a [`MonoAudio`](../src/TaikoMapper.Audio/Decoding/MonoAudio.cs) — samples plus a sample rate.

## 2.2 Onsets via spectral flux

An **onset** is the start of a note-like event — a drum hit, a plucked string, a vocal syllable. We
don't need to identify *what* made the sound, only *when* energy suddenly appears.

The signal is cut into short overlapping frames — a **narrow ~512-sample window, hop 128**. Each frame is
run through a **Fast Fourier Transform**, which decomposes it into how much energy sits at each frequency.
Comparing one frame's spectrum to the previous and summing only the *increases* (half-wave-rectified
**spectral flux**) gives a number per frame that spikes when new energy arrives. That per-frame series
is the **onset detection function**.

The window is deliberately narrow: two drum hits closer together than the window smear into a single bump,
so a wide window would miss fast bursts. Tempo and offset detection instead use a separate, **wider** pass
(§2.3) — there, averaging out sub-beat detail is exactly what keeps the beat from being mistaken for a
subdivision.

[`SpectralFluxAnalyzer`](../src/TaikoMapper.Audio/Onsets/SpectralFluxAnalyzer.cs) computes this and, in the same
pass, the per-frame energy in six **log-spaced frequency bands** (bass → treble). The bands are the
song's coarse *timbre* over time — what distinguishes a kick drum from a hi-hat from a vocal — and the
model later uses them as features. The output is an
[`OnsetEnvelope`](../src/TaikoMapper.Audio/Onsets/OnsetEnvelope.cs): the flux series plus the band energies.

## 2.3 Tempo

Music is periodic: beats recur at a roughly fixed spacing. **Autocorrelation** of the onset function —
how well it lines up with a time-shifted copy of itself — peaks at that spacing. The peak's lag gives
the beat period, and so the tempo in BPM. This runs on a **wider-window** onset function than §2.2: a
sharp one has strong peaks at every sub-beat onset, so the autocorrelation would lock onto a subdivision
and report double (or quadruple) the true BPM.

The catch is **octave ambiguity**: a 120 BPM track also correlates at 60 and 240. To resolve it,
[`TempoEstimator`](../src/TaikoMapper.Audio/Timing/TempoEstimator.cs) weights candidates by a broad log-Gaussian
**prior** centered on typical osu! tempos, so a sensible octave wins without hard-coding one value. A
faster octave (2× or 3×) then replaces the pick only if it correlates *better*: eighth-note hi-hats make
the double tempo correlate almost as well as the beat, and accepting "almost as well" doubled a quarter
of real osu! songs. Ties go to the slower tempo, so a bare click track at 255 BPM may read as 127.5 —
the same pulse with eighth notes.

One lag can also mistake the tempo for **3⁄2 or 2⁄3** of it: a figure that puts hits a beat and a half apart
(3+3+2 rhythms, dotted phrasing) correlates best there, and a 250 BPM song reads as 167. So the pick is
checked against its 3⁄2, 2⁄3, 4⁄3 and 3⁄4 by the *average* correlation at one to eight beats: only the real
beat keeps lining up bar after bar. On a 554-song sample this fixed 22 of the 26 songs read at such a ratio
and broke 3, without moving any song to another octave.

**Refining the BPM.** Autocorrelation only pins the tempo to ~1 BPM — but even half a BPM off drifts the
grid by hundreds of milliseconds over a few minutes. So the tempo is then *refined*: the analyzer measures
how the beat **phase** drifts across the whole song, and a linear drift is precisely a BPM error (its
slope gives the exact correction). Using the whole track as the baseline makes this far more accurate than
the autocorrelation lag — the grid stays aligned end to end instead of only near the start. The phase is
followed modulo **half a beat**, so a section where the off-beat briefly folds stronger than the beat is
not mistaken for drift.

**Whole-number BPMs.** Nine osu! songs in ten have a whole-number BPM (producers set one in their DAW), and
the refinement lands within a few tenths of it. A refined BPM within 0.3 of a whole number is taken as that
number: on a 500-set sample this made four times as many songs exactly right, and a tenth of a BPM is already
a quarter-beat slip over three minutes.

## 2.4 Automatic timing

Knowing the tempo isn't enough — we need *where* the beats land (the **offset**), and that has to stay
correct for the whole song. [`TimingAnalyzer`](../src/TaikoMapper.Audio/Timing/TimingAnalyzer.cs) produces a list
of **timing segments** (each a start time + BPM, i.e. one osu! timing point) in two tiers.

**Tier 1 — offset and drift.** The precise offset is the beat *phase* that best aligns the onset
function to a grid at the detected tempo (a comb fold over one beat, refined to sub-frame resolution).
The fold can lock onto the **off-beat** — half a beat away — when hi-hats or snares dominate the onset
function, so the analyzer weighs the evidence for each phase and moves to the other one when it has more:
- **Attacks.** The beat is where the drums and voice hit. Each of the bass-to-upper-mid bands (2–5 of the six;
  roughly 130 Hz–7.8 kHz) votes by how much stronger its attacks are on one phase than on the other (the log of
  the ratio), so every band has the same say however loud it is. Sub-bass (rumble, off-beat basslines) and the
  top band (hi-hats, as often between beats as on them) are left out.
- **Starts.** Songs and sections start on a beat: the song's first strong onset and its 16 biggest rises in
  loudness (from the beat before to the beat after) vote for the phase they are nearer. They decide when the
  bands come out close.

Summing the bands' attacks instead let the loudest band decide: a hardbass song with its kick body on the beat
and its hats and upper mids on the off-beat came out a 2% tie, and the grid sat on the off-beat. Across the
corpus, with the map's BPM given, maps off by half a beat went from 1,004 to 561 of 15,974, and the share of
the map's beats on the fully automatic grid from 83.9% to 85.3%.

Because the BPM is refined precisely (§2.3), the grid no longer slides — a constant-tempo song is **one
segment** for its whole length. Only when the BPM is given by hand (`--bpm`, which is used exactly as given)
does the analyzer also track the phase in sliding windows and emit a **re-anchoring segment** (same BPM,
corrected offset) once the drift grows well past tolerance. On the automatic path these re-anchors were
measured to do more harm than good: with a refined BPM there is no drift left, and a locally ambiguous
section (syncopation, a breakdown) could fool the tracker into shifting a stretch of the map onto the wrong
phase.

**Sections on another beat.** Some songs keep their tempo but not their beat: a long section's hits sit a fraction
of a beat away from the rest. In D-Frek's "Can Can (Frenchcore Version)" the intro's hits come a third of a beat after
the drop's grid for 30 s; the song's offset follows the louder drop, so the generated notes there all landed a third
of a beat early. Mappers give such a section a timing point of its own at the same BPM (72 of the corpus's 4,344
sets, for 10 s or more). [`PhaseShifts`](../src/TaikoMapper.Audio/Timing/PhaseShifts.cs) finds them with stricter
rules than the drift tracker above:

- the onset function is folded into one beat over four-bar windows a bar apart, against the grid;
- windows in a row that agree on a shift of at least a tenth of a beat, each folding at least 1.3× stronger there than
  on the grid, make a candidate section (two stray windows may sit inside it); about half a beat is left alone, as
  that is where hi-hats and off-beat basses fold in sections that keep the beat;
- over at least eight bars, the onset function must peak 1.5× higher on the section's beats than on the grid's, and
  the section's own half-beat vote decides between its fold and the other half;
- its edges go on the beat that best splits the peaks, the grid's before and the section's after (and back).

A tempo a little off drifts away from the beat the same way, a section at a time, and is followed the same way. On the
72 sets whose maps re-phase a section, the share of the map's beats on our grid (below) went from 59.9% to 67.2% (maps
at 90% or more: 47 → 74 of 179, none worse); on the 500-set sample, from 84.8% to 86.2% (1,419 → 1,438 of 1,847;
five maps lost a point). Leaving alone shifts that kept moving one way, as a drifting tempo makes them, gave 85.9%.

**Short sections at another tempo.** The tempo regions need three 8 s windows to agree before they change tempo, so a
section shorter than about 16 s keeps its region's tempo. "Can Can"'s build-up runs at 190.5 BPM for 8 s before a
200 BPM drop; on the song's grid its hits slid more than a beat late by the drop. [`ShortTempoSections`](../src/TaikoMapper.Audio/Timing/ShortTempoSections.cs)
runs last, after the sections on another beat:

- for every tempo from 0.82× to 1.22× the region's (not within 2% of it) and every phase, a grid's beats are scored on
  the onset function against how well the region's tempo does there over nine beats, at its best phase there (so a
  section merely on another beat stays the region's); the stretch where the grid does best, each beat less a small
  cost, is a candidate;
- refined in tempo and phase, it is kept if it covers at least 8 beats and 3 s, its beats sit well up the onset
  function, and clearly above the region's tempo at its best phase over the same stretch;
- it gets a timing point at its first beat, and the region's grid (the timing point in force there, when the region
  was re-phased) resumes on its first beat after the section.

On the 136 corpus sets whose maps have a 4–30 s section at another tempo, the share of the map's beats on our grid
went from 59.8% to 62.4% (165 maps better, 5 worse); on the 500-set sample, from 86.2% to 86.8% (101 better, 33
worse); on the 72 sets with a re-phased section, from 67.2% to 67.7%. Of the sections kept, the maps use the same
tempo for 2,825 s of them and keep the region's for 60 s. Requiring 16 beats and 4 s scored a little lower; requiring
the section to fit better than ¾, ⅔, 4/3 and 3/2 of its tempo only dropped sections the maps agree with.

**Tier 2 — tempo changes.** Some songs genuinely change tempo. The analyzer estimates the tempo in
large sliding windows and looks for a sustained shift. The trap is that dense sections make a window's
estimate lock onto a simple *metrical ratio* of the true tempo (×½, ×4⁄3, ×2…) — a false alarm. So any
window whose tempo is close to such a ratio of the song's dominant tempo is treated as the same tempo;
only a genuinely different value, sustained over three windows, opens a new region. A region's tempo is the
**median** of its windows, not the mean, so a stray window that never became a change can't pull it off.
Windows still invent regions where the beat is unclear (an ambient intro, a breakdown), so each region is then
checked as a whole: one whose onsets line up at its neighbour's tempo at least 95% as well as at its own is
merged into that neighbour.
The result is conservative by design: constant-tempo songs stay one tempo.

**Tempo ramps.** Some songs speed up or slow down gradually: speedcore intros, accelerating breakdowns. A ramp
never gives three windows that agree, so the windows put it under one tempo. In Kobaryo's "Tool-Assisted Speedcore
(TQBF Frame Advance RMX)", whose first 28 s go from 100 to 196 BPM, the first 24 s got 211 BPM and the intro played
clunky. [`TempoRamps`](../src/TaikoMapper.Audio/Timing/TempoRamps.cs) follows such a region beat by beat:
- **Which regions.** A region is *steady* when at least 60% of its windows are at its tempo, or an octave of it
  (within 3%). A region that isn't, and whose windows trend one way (a rank correlation with time of 0.6 or more,
  each window folded by octaves toward the one before), may be a ramp. Single-tempo songs are never touched.
- **Tracking.** The tracker starts on a downbeat of a steady neighbour, a few seconds inside it. A dynamic programme
  then follows the beats into the ramp. Each beat may be up to 3.5% longer or shorter than the one before, at a cost.
  A path scores the onset function where its beats land, plus how much the music around each beat repeats at that
  beat's length (the onset function's autocorrelation over ±2 s). This stops a path from wandering through beat
  lengths the music doesn't have. It may run at the neighbour's beat, half of it or double it; dense music often
  repeats at double the beat, and a ramp is easier to follow there. The beats are brought back to the neighbour's
  level afterwards.
- **Timing points.** The tracked beats are lightly smoothed. They become a timing point per bar, aligned with the
  neighbour's downbeats, at the bar's mean beat length; or one per beat where a bar's length would miss a beat by
  more than 5 ms. The ramp starts and ends where the tracked beats leave the steady grids, so those grids keep
  their phase. A ramp between two steady regions is tracked through to the second one's grid.
- **Kept only if better.** The ramp's beats must sit clearly higher on the (locally normalised) onset function than
  the region's single tempo's beats did. The ramp must also change the tempo by at least 6% end to end, and never by
  more than 8% from one timing point to the next.

On the Kobaryo song this gives 39 timing points from 101.7 to 198.6 BPM, close to the mapper's 25 (100 to 196).
91% of the map's intro beats are now on our grid, and the whole song's share went from 68% to 74%. On the 107 corpus
sets whose maps have a ramp of 8 s or more, the share went from 53.1% to 55.0% (22 better, 3 worse). On the
500-set `timing-eval` sample, 15 songs got ramps: two lost 6–7 points, the others kept or gained up to 38 points.
The mean share went from 84.7% to 84.8%.

How well all this works is measured, not guessed: `timing-eval` reports the share of a map's own beats,
over the whole song, that land within 20 ms of the automatic grid.

Every decision can be looked at: given a [`TimingTrace`](../src/TaikoMapper.Audio/Timing/TimingTrace.cs)
(`RhythmAnalyzer.Analyze(…, trace)`), detection records the tempo windows (as found, median-filtered, snapped),
the regions before and after merging, and for each region the tempo found, refined (with the phase slope and its
windows) and used, where the beat fold put the beat, each half-beat vote (bands 1–4, the first onset, the section
starts), each tempo ramp tried (its span, tempos, gain and whether it was kept), each section found on another beat (its
span, shift, gain and whether it got its own timing point), each short section tried at another tempo (its span,
tempo, gain, fit and whether it was kept) and, for a BPM given by hand, the
drift per window and the re-anchors. It only records: the timing is the
same with or without one (tested on synthetic tracks and checked on corpus songs). The analysis page shows it
([docs/08](08-website.md), 8.3).

Manual `--bpm`/`--offset` always override detection — fully automatic timing is the hardest part of the
whole system and will be wrong on some tracks. The [`timing-eval`](06-cli.md) command scores the
detector against a folder of real maps' human timing points, so its accuracy is measurable.

## 2.5 Peak-picking and quantization

The onset function is continuous; we want discrete events.
[`OnsetPeakPicker`](../src/TaikoMapper.Audio/Onsets/OnsetPeakPicker.cs) finds local maxima that stand out above
an adaptive local threshold — the actual onsets.

Each onset is then **quantized**: snapped to the nearest **beat subdivision** of its active timing
segment. Taiko notes sit on simple fractions of a beat — 1/1, 1/2, 1/3, 1/4, 1/6, 1/8 (and finer 1/12,
1/16). [`RhythmQuantizer`](../src/TaikoMapper.Audio/Grid/RhythmQuantizer.cs) records, per onset, the snapped time,
which subdivision it landed on, the signed residual (how far it moved), and whether it was close enough
to count as on-tick. The residual lets later steps distinguish a confident snap from a guess.

## 2.6 The rhythm grid

The output is a [`RhythmGrid`](../src/TaikoMapper.Domain/Rhythm/RhythmGrid.cs): the ordered
[`TimingSegment`](../src/TaikoMapper.Domain/Timing/TimingSegment.cs)s plus the quantized onsets. A timing segment
knows how to convert between absolute time and beats (`TimeToBeats` / `BeatsToTime`), which is what lets
every later step speak in *ticks* (48 per beat) rather than milliseconds. Because the grid carries
multiple segments, a song with drift or tempo changes is represented faithfully, and the notes the
model places stay aligned to the music throughout.

[`GridAnalyzer`](../src/TaikoMapper.Audio/Grid/GridAnalyzer.cs) ties it together: audio in, rhythm
grid out.
