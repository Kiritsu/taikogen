using NUnit.Framework;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Audio.Timing;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Audio.Tests.Timing;

public class TimingAnalyzerTests
{
    private const int SampleRate = 44100;
    private const int HopSize = 256;
    private const int FrameSize = 1024;

    /// <summary>An onset envelope with an impulse every <paramref name="impulsePeriodFrames"/> frames.</summary>
    private static OnsetEnvelope ClickTrack(int frames, double impulsePeriodFrames)
    {
        var flux = new double[frames];
        for (double pos = 0; pos < frames; pos += impulsePeriodFrames)
        {
            var f = (int)Math.Round(pos);
            if (f < frames)
                flux[f] = 1.0;
        }
        return new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize);
    }

    private static double PeriodFrames(double bpm) => 60.0 * ((double)SampleRate / HopSize) / bpm;

    [Test]
    public void Refine_bpm_corrects_a_slightly_wrong_tempo_from_the_phase_drift()
    {
        // True click track at 150 BPM; a slightly-wrong 151 BPM drifts, and the slope should pull it back.
        var odf = ClickTrack(frames: 9000, impulsePeriodFrames: PeriodFrames(150.0)); // ~52 s

        var refined = new TimingAnalyzer().RefineBpm(odf, 151.0);
        var unchanged = new TimingAnalyzer().RefineBpm(odf, 150.0);

        Assert.Multiple(() =>
        {
            Assert.That(refined, Is.EqualTo(150.0).Within(0.5), "the phase-drift slope corrects the wrong BPM");
            Assert.That(unchanged, Is.EqualTo(150.0).Within(0.3), "an already-correct BPM is left alone");
        });
    }

    [Test]
    public void Constant_aligned_tempo_yields_a_single_segment()
    {
        var period = PeriodFrames(120.0);
        var odf = ClickTrack(frames: 5200, impulsePeriodFrames: period); // ~30 s on the grid

        var segments = new TimingAnalyzer().Analyze(odf, bpm: 120.0);

        Assert.That(segments, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_drifting_grid_is_re_anchored_into_multiple_same_bpm_segments()
    {
        // Clicks slightly faster than the analysed BPM ⇒ the phase drifts ⇒ re-anchors needed.
        var period = PeriodFrames(120.0);
        var odf = ClickTrack(frames: 5200, impulsePeriodFrames: period * 0.98);

        var segments = new TimingAnalyzer().Analyze(odf, bpm: 120.0);

        Assert.Multiple(() =>
        {
            Assert.That(segments.Count, Is.GreaterThan(1), "drift should produce re-anchoring segments");
            Assert.That(segments, Has.All.Matches<TimingSegment>(s => Math.Abs(s.Bpm - 120.0) < 1e-9),
                "Tier 1 keeps one BPM and only re-anchors the offset");
            Assert.That(segments.Select(s => s.StartMs), Is.Ordered.Ascending, "segments start in order");
        });
    }

    /// <summary>A click track that runs at <paramref name="bpm1"/> then switches to <paramref name="bpm2"/>.</summary>
    private static OnsetEnvelope TwoTempoClickTrack(int frames, int splitFrame, double bpm1, double bpm2)
    {
        var flux = new double[frames];
        for (double pos = 0; pos < splitFrame; pos += PeriodFrames(bpm1))
            flux[(int)Math.Round(pos)] = 1.0;
        for (double pos = splitFrame; pos < frames; pos += PeriodFrames(bpm2))
        {
            var f = (int)Math.Round(pos);
            if (f < frames)
                flux[f] = 1.0;
        }
        return new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize);
    }

    [Test]
    public void Multi_tempo_detects_a_tempo_change_into_two_regions()
    {
        // 0–20 s @160 BPM, then 20–40 s @200 BPM.
        var odf = TwoTempoClickTrack(frames: 6891, splitFrame: 3445, bpm1: 160.0, bpm2: 200.0);

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 180.0);

        Assert.Multiple(() =>
        {
            Assert.That(segments.Count, Is.GreaterThanOrEqualTo(2), "a tempo change should split into regions");
            Assert.That(segments.Any(s => Math.Abs(s.Bpm - 160.0) <= 6.0), Is.True, "first region ≈160 BPM");
            Assert.That(segments.Any(s => Math.Abs(s.Bpm - 200.0) <= 6.0), Is.True, "second region ≈200 BPM");
            Assert.That(segments.Select(s => s.StartMs), Is.Ordered.Ascending);
        });
    }

    [Test]
    public void Multi_tempo_keeps_a_constant_tempo_song_at_one_tempo()
    {
        var odf = ClickTrack(frames: 6891, impulsePeriodFrames: PeriodFrames(180.0));

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 180.0);

        // No false tempo split: every segment is one tempo, ~180 (BPM refinement may nudge it a hair).
        Assert.Multiple(() =>
        {
            Assert.That(segments, Has.All.Matches<TimingSegment>(s => Math.Abs(s.Bpm - 180.0) <= 0.5));
            Assert.That(segments.Select(s => Math.Round(s.Bpm, 3)).Distinct().Count(), Is.EqualTo(1), "a single tempo");
        });
    }

    [Test]
    public void The_beat_is_where_the_mids_attack_even_when_bass_and_hats_fold_stronger_on_the_off_beat()
    {
        // 150 BPM: a snare-like hit (bands 2–3) on each beat, an off-beat bass note (band 0) with a hi-hat (band 5)
        // between them, and the off-beat louder in the overall flux, so the flux fold alone locks onto it.
        const int bands = 6;
        const int frames = 6891;
        const int firstBeat = 20;
        var period = PeriodFrames(150.0);
        var flux = new double[frames];
        var energy = new double[frames * bands];
        for (var beat = firstBeat + 0.0; beat + period / 2 < frames; beat += period)
        {
            var on = (int)Math.Round(beat);
            var off = (int)Math.Round(beat + period / 2);
            flux[on] = 0.6;
            energy[on * bands + 2] = energy[on * bands + 3] = 1.0;
            flux[off] = 1.0;
            energy[off * bands + 0] = energy[off * bands + 5] = 1.0;
        }
        var odf = new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize, energy, bands);

        var segment = new TimingAnalyzer().Analyze(odf, bpm: 150.0)[0];

        var beatMs = 60_000.0 / 150.0;
        var error = Math.IEEERemainder(segment.StartMs - odf.FrameToMs(firstBeat), beatMs);
        Assert.That(Math.Abs(error), Is.LessThan(10.0), "the grid sits on the snare, not half a beat away");
    }

    [Test]
    public void When_the_bands_lean_slightly_off_the_beat_the_grid_goes_where_the_song_and_its_sections_start()
    {
        // 150 BPM, as loud throughout: the same hit on each beat and off-beat in bands 1–4, the off-beat's a little
        // stronger there and in the flux (so the fold locks onto it). The song starts on a beat, and so does the music
        // after an eight-beat break.
        const int bands = 6;
        const int frames = 6891;
        const int firstBeat = 200;
        var period = PeriodFrames(150.0);
        var breakStart = (int)Math.Round(firstBeat + 20 * period);
        var breakEnd = (int)Math.Round(firstBeat + 28 * period);
        var flux = new double[frames];
        var energy = new double[frames * bands];
        for (var f = firstBeat; f < frames - 50; f++)
            if (f < breakStart || f >= breakEnd)
                energy[f * bands] = 10.0; // the song's steady loudness, all in band 0 between hits

        for (var k = 0; firstBeat + (k + 1) * period < frames - 50; k++)
        {
            if (k is >= 20 and < 28)
                continue;
            foreach (var (at, strength) in new[] { (firstBeat + k * period, 1.0), (firstBeat + (k + 0.5) * period, 1.05) })
            {
                var hit = (int)Math.Round(at);
                flux[hit] = strength - 0.1;
                for (var f = hit; f < hit + 4; f++)
                {
                    energy[f * bands] = 10.0 - 4 * strength; // moves into bands 1–4: the loudness stays the same
                    for (var b = 1; b <= 4; b++)
                        energy[f * bands + b] = strength;
                }
            }
        }
        var odf = new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize, energy, bands);

        var segment = new TimingAnalyzer().Analyze(odf, bpm: 150.0)[0];

        var beatMs = 60_000.0 / 150.0;
        var error = Math.IEEERemainder(segment.StartMs - odf.FrameToMs(firstBeat), beatMs);
        Assert.That(Math.Abs(error), Is.LessThan(10.0), "the grid sits where the song and the music after the break start");
    }

    [Test]
    public void A_region_its_neighbours_tempo_explains_as_well_is_merged_into_it()
    {
        var odf = ClickTrack(frames: 6891, impulsePeriodFrames: PeriodFrames(180.0)); // 40 s, 180 BPM throughout

        var regions = TimingAnalyzer.MergeExplainedRegions(odf, [(0, 2000, 137.0), (2000, 6891, 180.0)]);

        Assert.That(regions, Is.EqualTo(new[] { (0, 6891, 180.0) }));
    }

    [Test]
    public void Regions_at_different_tempos_stay_apart()
    {
        var odf = TwoTempoClickTrack(frames: 6891, splitFrame: 3445, bpm1: 160.0, bpm2: 200.0);

        var regions = TimingAnalyzer.MergeExplainedRegions(odf, [(0, 3445, 160.0), (3445, 6891, 200.0)]);

        Assert.That(regions, Has.Count.EqualTo(2));
    }
    [Test]
    public void A_trace_records_the_tempo_windows_and_regions_and_changes_nothing()
    {
        var odf = TwoTempoClickTrack(frames: 6891, splitFrame: 3445, bpm1: 160.0, bpm2: 200.0);
        var trace = new TimingTrace();

        var plain = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 180.0);
        var traced = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 180.0, trace: trace);

        Assert.Multiple(() =>
        {
            Assert.That(traced, Is.EqualTo(plain), "the same timing with a trace");
            Assert.That(trace.TempoWindows, Has.Count.GreaterThan(5));
            Assert.That(trace.TempoWindows.Select(w => w.CenterMs), Is.Ordered.Ascending);
            Assert.That(trace.RegionsFound, Has.Count.GreaterThanOrEqualTo(trace.Regions.Count), "merging only removes regions");
            Assert.That(trace.Regions.Select(r => r.Bpm), Is.EqualTo(plain.Select(s => s.Bpm)), "one region traced per segment");
            Assert.That(trace.Regions.Select(r => r.OffsetMs), Is.EqualTo(plain.Select(s => s.StartMs)));
            Assert.That(trace.Regions, Has.All.Matches<RegionTrace>(r => r.RefinedBpm is not null && r.SlopeWindows.Count >= 3), "each refined from its slope");
            Assert.That(trace.Regions, Has.All.Matches<RegionTrace>(r => r.DriftToleranceMs is null && r.DriftWindows.Count == 0), "no drift tracking once refined");
        });
    }

    [Test]
    public void A_trace_records_the_drift_and_its_re_anchors_with_a_bpm_given()
    {
        var odf = ClickTrack(frames: 5200, impulsePeriodFrames: PeriodFrames(120.0) * 0.98);
        var trace = new TimingTrace();

        var plain = new TimingAnalyzer().Analyze(odf, bpm: 120.0);
        var traced = new TimingAnalyzer().Analyze(odf, bpm: 120.0, trace: trace);

        var region = trace.Regions.Single();
        Assert.Multiple(() =>
        {
            Assert.That(traced, Is.EqualTo(plain));
            Assert.That(trace.TempoWindows, Is.Empty, "no tempo detection with a BPM given");
            Assert.That(region.RefinedBpm, Is.Null);
            Assert.That(region.EstimatedBpm, Is.EqualTo(120.0));
            Assert.That(region.DriftToleranceMs, Is.GreaterThanOrEqualTo(15.0));
            Assert.That(region.DriftWindows.Count(w => w.Reanchored), Is.EqualTo(plain.Count - 1), "a re-anchor per segment after the first");
            Assert.That(region.DriftWindows.Where(w => w.Reanchored), Has.All.Matches<DriftWindowTrace>(w => Math.Abs(w.DriftMs) > region.DriftToleranceMs));
        });
    }

    [Test]
    public void A_trace_records_how_the_half_beat_vote_went()
    {
        // A snare on each beat, a louder bass note and hi-hat off it: the vote decides which half is the beat.
        const int bands = 6;
        const int frames = 6891;
        var period = PeriodFrames(150.0);
        var flux = new double[frames];
        var energy = new double[frames * bands];
        for (var beat = 20.0; beat + period / 2 < frames; beat += period)
        {
            var on = (int)Math.Round(beat);
            var off = (int)Math.Round(beat + period / 2);
            flux[on] = 0.6;
            energy[on * bands + 2] = energy[on * bands + 3] = 1.0;
            flux[off] = 1.0;
            energy[off * bands + 0] = energy[off * bands + 5] = 1.0;
        }
        var odf = new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize, energy, bands);
        var trace = new TimingTrace();

        var segment = new TimingAnalyzer().Analyze(odf, bpm: 150.0, trace: trace)[0];

        var region = trace.Regions[0];
        Assert.Multiple(() =>
        {
            Assert.That(region.BandVotes, Has.Count.EqualTo(4), "bands 1–4");
            Assert.That(region.BandVotes.Sum() + region.FirstOnsetVote + region.SectionStartVote, Is.EqualTo(region.Vote).Within(1e-9), "the votes add up");
            Assert.That(region.BandVotes[1] + region.BandVotes[2], Is.LessThan(0), "the snare's bands vote for its half");
            Assert.That(region.HalfBeatShifted, Is.EqualTo(region.Vote > 0));
            var moved = Math.Abs(Math.IEEERemainder(region.FoldOffsetMs - segment.StartMs, 60_000.0 / 150.0));
            Assert.That(moved, Is.EqualTo(region.HalfBeatShifted ? 200.0 : 0.0).Within(1e-6), "half a beat from the fold, when moved");
            Assert.That(region.OffsetMs, Is.EqualTo(segment.StartMs));
        });
    }

    /// <summary>
    /// Beats speeding up evenly from <paramref name="fromBpm"/> to <paramref name="toBpm"/> over
    /// <paramref name="rampSeconds"/>, then steady at <paramref name="toBpm"/> to <paramref name="seconds"/>.
    /// </summary>
    private static (OnsetEnvelope Odf, List<double> BeatsMs) RampClickTrack(double fromBpm, double toBpm, double rampSeconds, double seconds)
    {
        var frameRate = (double)SampleRate / HopSize;
        var flux = new double[(int)(seconds * frameRate)];
        var beats = new List<double>();
        for (var t = 0.2; t < seconds; t += 60.0 / (t < rampSeconds ? fromBpm + (toBpm - fromBpm) * t / rampSeconds : toBpm))
        {
            var f = (int)Math.Round(t * frameRate);
            if (f >= flux.Length)
                break;
            flux[f] = 1.0;
            beats.Add(f / frameRate * 1000.0);
        }
        return (new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize), beats);
    }

    /// <summary>The share of <paramref name="beatsMs"/> within 20 ms of a beat of the timing point in force there.</summary>
    private static double OnGrid(IReadOnlyList<TimingSegment> segments, IEnumerable<double> beatsMs)
    {
        var list = beatsMs.ToList();
        return list.Count(t =>
        {
            var segment = segments.LastOrDefault(s => s.StartMs <= t + 1, segments[0]);
            var r = ((t - segment.StartMs) % segment.BeatLengthMs + segment.BeatLengthMs) % segment.BeatLengthMs;
            return Math.Min(r, segment.BeatLengthMs - r) <= 20;
        }) / (double)list.Count;
    }

    [Test]
    public void A_song_speeding_up_is_followed_beat_by_beat_into_its_steady_tempo()
    {
        // Like Kobaryo's "Tool-Assisted Speedcore (TQBF Frame Advance RMX)": 100 → 196 BPM over 28 s, then 196.
        var (odf, beats) = RampClickTrack(fromBpm: 100, toBpm: 196, rampSeconds: 28, seconds: 90);
        var trace = new TimingTrace();

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 196.0, trace: trace);

        Assert.Multiple(() =>
        {
            Assert.That(trace.Ramps.Any(r => r.Accepted), Is.True, "the ramp is followed");
            Assert.That(segments.Count, Is.GreaterThan(10), "a timing point every bar or so through the ramp");
            Assert.That(segments[0].Bpm, Is.EqualTo(100).Within(6), "it starts at the slow tempo, not double it");
            Assert.That(segments[^1].Bpm, Is.EqualTo(196).Within(0.5), "and ends on the steady tempo");
            Assert.That(segments.Select(s => s.StartMs), Is.Ordered.Ascending);
            Assert.That(OnGrid(segments, beats.Where(b => b < 28_000)), Is.GreaterThanOrEqualTo(0.9), "the ramp's beats are on the grid");
            Assert.That(OnGrid(segments, beats.Where(b => b >= 28_000)), Is.GreaterThanOrEqualTo(0.98), "so are the steady part's");
        });
    }

    [Test]
    public void A_sudden_tempo_change_is_not_taken_for_a_ramp()
    {
        var odf = TwoTempoClickTrack(frames: 6891, splitFrame: 3445, bpm1: 160.0, bpm2: 200.0);
        var trace = new TimingTrace();

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 180.0, trace: trace);

        Assert.Multiple(() =>
        {
            Assert.That(segments, Has.Count.EqualTo(2));
            Assert.That(trace.Ramps, Is.Empty, "both regions are steady: nothing to follow");
        });
    }

    /// <summary>
    /// A steady track at <paramref name="bpm"/>: beats on one grid, except from <paramref name="shiftFrom"/> to
    /// <paramref name="shiftTo"/> seconds, where they come <paramref name="shiftBeats"/> of a beat later, a little softer.
    /// Half-beat clicks, softer still, play throughout.
    /// </summary>
    private static (OnsetEnvelope Odf, List<double> BeatsMs) ShiftedSectionTrack(double bpm, double seconds, double shiftFrom, double shiftTo, double shiftBeats)
    {
        var frameRate = (double)SampleRate / HopSize;
        var flux = new double[(int)(seconds * frameRate)];
        var beats = new List<double>();
        var beat = 60.0 / bpm;
        for (var k = 0; ; k++)
        {
            var t = 0.25 + k * beat;
            var shifted = t >= shiftFrom && t < shiftTo;
            if (shifted)
                t += shiftBeats * beat;
            var f = (int)Math.Round(t * frameRate);
            var off = (int)Math.Round((t + beat / 2) * frameRate);
            if (off >= flux.Length)
                break;
            flux[f] = shifted ? 0.7 : 1.0;
            flux[off] = 0.3;
            beats.Add(f / frameRate * 1000.0);
        }
        return (new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize), beats);
    }

    [Test]
    public void A_long_section_on_another_beat_at_the_same_tempo_gets_its_own_timing_point()
    {
        // Like D-Frek's "Can Can (Frenchcore Version)": 200 BPM throughout, the intro's beat a third of a beat later.
        var (odf, beats) = ShiftedSectionTrack(bpm: 200, seconds: 120, shiftFrom: 0, shiftTo: 40, shiftBeats: 1.0 / 3);
        var trace = new TimingTrace();

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 200.0, trace: trace);

        Assert.Multiple(() =>
        {
            Assert.That(segments, Has.Count.EqualTo(2), "the intro, then the rest");
            Assert.That(segments.Select(s => s.Bpm), Is.All.EqualTo(200).Within(0.01));
            Assert.That(segments[1].StartMs, Is.EqualTo(40_000).Within(400), "the change is where the beat moves");
            Assert.That(OnGrid(segments, beats.Where(b => b < 40_000)), Is.GreaterThanOrEqualTo(0.98), "the intro's beats are on its grid");
            Assert.That(OnGrid(segments, beats.Where(b => b >= 40_000)), Is.GreaterThanOrEqualTo(0.98), "so are the rest's");
            Assert.That(trace.PhaseShifts.Single(p => p.Accepted).ShiftMs, Is.EqualTo(100).Within(5).Or.EqualTo(-200).Within(5));
        });
    }

    [Test]
    public void A_section_in_the_middle_on_another_beat_is_put_back_on_the_grid_after_it()
    {
        var (odf, beats) = ShiftedSectionTrack(bpm: 170, seconds: 120, shiftFrom: 40, shiftTo: 75, shiftBeats: 0.25);

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 170.0);

        Assert.Multiple(() =>
        {
            Assert.That(segments, Has.Count.EqualTo(3));
            Assert.That(OnGrid(segments, beats), Is.GreaterThanOrEqualTo(0.97));
        });
    }

    [Test]
    public void A_section_stressing_the_off_beat_keeps_the_grid()
    {
        // Half a beat later is where hi-hats and off-beat basses fold: not a section of its own.
        var (odf, _) = ShiftedSectionTrack(bpm: 180, seconds: 120, shiftFrom: 40, shiftTo: 80, shiftBeats: 0.5);
        var trace = new TimingTrace();

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 180.0, trace: trace);

        Assert.That(segments, Has.Count.EqualTo(1));
    }

    [Test]
    public void A_steady_song_keeps_one_timing_point()
    {
        var (odf, _) = ShiftedSectionTrack(bpm: 175, seconds: 120, shiftFrom: 0, shiftTo: 0, shiftBeats: 0);
        var trace = new TimingTrace();

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 175.0, trace: trace);

        Assert.Multiple(() =>
        {
            Assert.That(segments, Has.Count.EqualTo(1));
            Assert.That(trace.PhaseShifts, Is.Empty);
        });
    }
    /// <summary>
    /// A click on every beat at <paramref name="bpm"/>, except from <paramref name="from"/> to <paramref name="to"/>
    /// seconds, where they run at <paramref name="sectionBpm"/>; the song's grid resumes on its first beat after. Before the
    /// section, the beats come <paramref name="introShiftBeats"/> of a beat later. Half-beat clicks, softer, play throughout.
    /// </summary>
    private static (OnsetEnvelope Odf, List<double> BeatsMs) TempoSectionTrack(
        double bpm, double seconds, double from, double to, double sectionBpm, double introShiftBeats = 0)
    {
        var frameRate = (double)SampleRate / HopSize;
        var flux = new double[(int)(seconds * frameRate)];
        var times = new List<double>();
        var beat = 60.0 / bpm;
        var t = 0.25;
        for (; t < Math.Min(from, seconds - 1); t += beat)
            times.Add(t + introShiftBeats * beat);
        t += introShiftBeats * beat;
        var sectionBeat = 60.0 / sectionBpm;
        for (; t < Math.Min(to, seconds - 1); t += sectionBeat)
            times.Add(t);
        var resume = 0.25 + Math.Ceiling((t - 0.25) / beat) * beat;
        for (t = resume; t < seconds - 1; t += beat)
            times.Add(t);

        var beats = new List<double>();
        for (var k = 0; k < times.Count; k++)
        {
            var f = (int)Math.Round(times[k] * frameRate);
            flux[f] = 1.0;
            if (k + 1 < times.Count)
                flux[(int)Math.Round((times[k] + times[k + 1]) / 2 * frameRate)] = 0.3;
            beats.Add(f / frameRate * 1000.0);
        }
        return (new OnsetEnvelope(flux, SampleRate, HopSize, FrameSize), beats);
    }

    [Test]
    public void A_short_section_at_another_tempo_gets_its_own_timing_point()
    {
        // Like the build-up of D-Frek's "Can Can (Frenchcore Version)": 8 s at 190.5 BPM in a 200 BPM song, too short for
        // the tempo regions.
        var (odf, beats) = TempoSectionTrack(bpm: 200, seconds: 120, from: 50, to: 58, sectionBpm: 190.5);
        var trace = new TimingTrace();

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 200.0, trace: trace);

        Assert.Multiple(() =>
        {
            Assert.That(segments, Has.Count.EqualTo(3), "before, the section, after");
            Assert.That(segments[1].Bpm, Is.EqualTo(190.5).Within(0.5));
            Assert.That(segments[1].StartMs, Is.EqualTo(50_000).Within(350), "the section starts where its tempo does");
            Assert.That(segments[2].Bpm, Is.EqualTo(200).Within(0.01));
            Assert.That(OnGrid(segments, beats), Is.GreaterThanOrEqualTo(0.97));
            Assert.That(trace.ShortTempos.Count(t => t.Accepted), Is.EqualTo(1));
        });
    }

    [Test]
    public void A_short_section_after_a_section_on_another_beat_keeps_both()
    {
        // The whole of "Can Can": the intro a third of a beat later than the drop's grid, then the build-up at 190.5 BPM.
        var (odf, beats) = TempoSectionTrack(bpm: 200, seconds: 120, from: 40, to: 48, sectionBpm: 190.5, introShiftBeats: 1.0 / 3);

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 200.0);

        Assert.Multiple(() =>
        {
            Assert.That(segments.Select(s => Math.Round(s.Bpm)), Is.EqualTo(new[] { 200.0, 190.0, 200.0 }).Or.EqualTo(new[] { 200.0, 191.0, 200.0 }));
            Assert.That(OnGrid(segments, beats), Is.GreaterThanOrEqualTo(0.97));
        });
    }

    [Test]
    public void A_steady_song_has_no_short_sections()
    {
        var (odf, _) = TempoSectionTrack(bpm: 185, seconds: 120, from: 120, to: 120, sectionBpm: 185);
        var trace = new TimingTrace();

        var segments = new TimingAnalyzer().AnalyzeMultiTempo(odf, bpmPrior: 185.0, trace: trace);

        Assert.Multiple(() =>
        {
            Assert.That(segments, Has.Count.EqualTo(1));
            Assert.That(trace.ShortTempos.Where(t => t.Accepted), Is.Empty);
        });
    }
}
