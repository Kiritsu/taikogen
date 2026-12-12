using TaikoMapper.Audio.Onsets;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Audio.Timing;

/// <summary>
/// Timing detection from the onset envelope. Two tiers:
/// <list type="bullet">
/// <item><b>Tier 1</b> (<see cref="Analyze"/>) — one known tempo: precise global offset, then the beat
/// <b>phase</b> is tracked in sliding windows and re-anchored (same BPM, corrected offset) when it
/// drifts, so a slightly-off BPM stays aligned the whole way through.</item>
/// <item><b>Tier 2</b> (<see cref="AnalyzeMultiTempo"/>) — detects tempo <i>changes</i>: windowed tempo
/// estimation + an octave-robust change-point split into tempo regions, each then handled by Tier 1.</item>
/// </list>
/// Both phase- and tempo-tracking are deliberately conservative (continuous unwrapping, smoothing,
/// hysteresis) so per-window jitter on real audio does not invent segments.
/// </summary>
/// <param name="driftFraction">With a BPM given by hand, re-anchor when the drift exceeds this fraction of a beat.</param>
/// <param name="minSegmentSeconds">Minimum gap between two re-anchors.</param>
/// <param name="bpmChangeThreshold">A new tempo must differ from its region's tempo by this many BPM...</param>
/// <param name="minStableWindows">...in this many consecutive windows (4 s apart) that agree within 6 BPM.</param>
/// <param name="roundBpmWithin">A detected BPM this close to a whole number is taken as that whole number.</param>
public sealed class TimingAnalyzer(
    double windowSeconds = 8.0,
    double stepSeconds = 2.0,
    double driftFraction = 0.45,
    double minSegmentSeconds = 12.0,
    TempoEstimator? tempo = null,
    double bpmChangeThreshold = 8.0,
    int minStableWindows = 3,
    double roundBpmWithin = 0.3)
{
    private readonly TempoEstimator _tempo = tempo ?? new TempoEstimator();

    // Tier-2 (tempo-change) knobs. Tempo changes are coarse, so the windows are large and a change must
    // be both sizable and sustained — most songs are single-tempo and must stay one region.
    private const double TempoWindowSeconds = 8.0;
    private const double TempoStepSeconds = 4.0;
    private const double BpmTolerance = 6.0; // the windows confirming a tempo change must agree within this

    private const double Smoothing = 0.25; // EMA factor for the tracked phase
    private const double MergeFraction = 0.95; // see MergeExplainedRegions

    /// <summary>Tier 1: one tempo throughout — detect the offset and re-anchor it on drift.</summary>
    /// <param name="trace">Records what was weighed and decided, when given; the result is the same either way.</param>
    public IReadOnlyList<TimingSegment> Analyze(OnsetEnvelope odf, double bpm, int beatsPerMeasure = 4, TimingTrace? trace = null)
    {
        ArgumentNullException.ThrowIfNull(odf);
        if (bpm <= 0 || !double.IsFinite(bpm))
            throw new ArgumentOutOfRangeException(nameof(bpm));

        var segments = new List<TimingSegment>();
        // A manual/asserted BPM is respected exactly (refine: false); drift is still re-anchored.
        AnchorRegion(odf, 0, odf.Flux.Length, bpm, beatsPerMeasure, isFirst: true, refine: false, segments, trace);
        return segments;
    }

    /// <summary>
    /// Tier 2: detect tempo changes (using <paramref name="bpmPrior"/> — the song's dominant tempo — to
    /// resolve octave ambiguity), splitting into tempo regions. Each region's BPM is refined from its phase drift
    /// (and taken as a whole number when close to one), then gets the Tier-1 offset — but no drift re-anchors,
    /// since refinement leaves none to correct. Ramps are then followed (<see cref="TempoRamps"/>), long sections whose
    /// beat sits off the grid get their own timing point (<see cref="PhaseShifts"/>), and so do short sections at another
    /// tempo (<see cref="ShortTempoSections"/>). A single-tempo song with
    /// one beat throughout yields one segment.
    /// </summary>
    /// <param name="trace">Records what was weighed and decided, when given; the result is the same either way.</param>
    public IReadOnlyList<TimingSegment> AnalyzeMultiTempo(OnsetEnvelope odf, double bpmPrior, int beatsPerMeasure = 4, TimingTrace? trace = null)
    {
        ArgumentNullException.ThrowIfNull(odf);
        if (bpmPrior <= 0 || !double.IsFinite(bpmPrior))
            throw new ArgumentOutOfRangeException(nameof(bpmPrior));

        var segments = new List<TimingSegment>();
        var windows = new List<(int Start, int End, double Bpm)>();
        var regions = DetectTempoRegions(odf, bpmPrior, trace, windows);
        // Fully-automatic: refine each region's BPM from its phase drift so the grid doesn't slide.
        for (var k = 0; k < regions.Count; k++)
            AnchorRegion(odf, regions[k].Start, regions[k].End, regions[k].Bpm, beatsPerMeasure, isFirst: k == 0, refine: true, segments, trace);
        // A region that is really a tempo ramp is followed beat by beat from a steady neighbour; a long section on
        // another beat at the same tempo, and a short section at another tempo, get their own timing points. Short
        // sections come last: split off first, they leave the regions too short to find a section on another beat in.
        var followed = TempoRamps.Follow(odf, regions, segments, windows, trace);
        return ShortTempoSections.Follow(odf, PhaseShifts.Follow(odf, followed, trace), trace);
    }

    /// <summary>
    /// Refines <paramref name="bpm"/> over the whole song by measuring how the beat phase drifts with time.
    /// A slightly-wrong BPM makes the phase drift linearly; the slope is the exact correction. Measured
    /// across the whole track this is far more precise than the autocorrelation lag, and it removes the slow
    /// drift that leaves the grid perfect near an anchor and off between anchors.
    /// </summary>
    public double RefineBpm(OnsetEnvelope odf, double bpm)
    {
        ArgumentNullException.ThrowIfNull(odf);
        return RefineBpmInRange(odf, 0, odf.Flux.Length, bpm);
    }

    private double RefineBpmInRange(OnsetEnvelope odf, int start, int end, double bpm, RegionTrace? trace = null)
    {
        if (bpm <= 0 || !double.IsFinite(bpm))
            return bpm;

        var flux = odf.Flux;
        var frameRate = odf.FrameRate;
        var beatMs = 60_000.0 / bpm;
        var periodFrames = 60.0 * frameRate / bpm;
        var windowFrames = Math.Max(1, (int)(windowSeconds * frameRate));
        var stepFrames = Math.Max(1, (int)(stepSeconds * frameRate));
        if (end - start < windowFrames * 2)
            return bpm; // too short to measure a reliable slope

        // Least-squares slope of the unwrapped beat phase (ms) versus time (ms). Unwrapped modulo half a beat: windows
        // where the off-beat folds stronger than the beat then change nothing, and the slope of a drift is the same.
        var halfBeatMs = beatMs / 2.0;
        double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
        var n = 0;
        var tracked = Mod(BestPhaseMs(flux, start, Math.Min(end, start + windowFrames), periodFrames, odf), halfBeatMs);
        for (var c = start + windowFrames / 2; c < end; c += stepFrames)
        {
            var s0 = Math.Max(start, c - windowFrames / 2);
            var s1 = Math.Min(end, c + windowFrames / 2);
            var raw = Mod(BestPhaseMs(flux, s0, s1, periodFrames, odf), halfBeatMs);
            tracked += WrapHalf(raw - tracked, halfBeatMs); // unwrap continuously — the true slope, no smoothing
            var t = odf.FrameToMs(c);
            sumX += t; sumY += tracked; sumXX += t * t; sumXY += t * tracked; n++;
            trace?.SlopeWindows.Add(new SlopeWindowTrace(t, tracked));
        }
        if (n < 3)
            return bpm;

        var denom = n * sumXX - sumX * sumX;
        if (Math.Abs(denom) < 1e-9)
            return bpm;

        var slope = (n * sumXY - sumX * sumY) / denom; // ms of phase per ms of time (dimensionless)
        if (trace is not null)
            trace.Slope = slope;
        // phase slope s ⇒ true bpm = bpm × (1 − s); clamp the correction to ±5% to guard against noise.
        var corrected = bpm * (1.0 - Math.Clamp(slope, -0.05, 0.05));
        return double.IsFinite(corrected) && corrected > 0 ? corrected : bpm;
    }

    /// <summary>
    /// Emits the segments for one tempo region [<paramref name="regionStart"/>, <paramref name="regionEnd"/>):
    /// a starting segment (the global offset for the first region; the first downbeat at/after the boundary
    /// otherwise), then drift re-anchors within the region.
    /// </summary>
    private void AnchorRegion(OnsetEnvelope odf, int regionStart, int regionEnd, double bpm, int meter, bool isFirst, bool refine, List<TimingSegment> segments, TimingTrace? trace)
    {
        RegionTrace? region = null;
        if (trace is not null)
        {
            region = new RegionTrace { StartMs = odf.FrameToMs(regionStart), EndMs = odf.FrameToMs(regionEnd), EstimatedBpm = bpm };
            trace.Regions.Add(region);
        }

        if (refine)
        {
            bpm = RefineBpmInRange(odf, regionStart, regionEnd, bpm, region);
            if (region is not null && region.Slope is not null)
                region.RefinedBpm = bpm;
            // Nine osu! songs in ten have a whole-number BPM, and the refinement lands within a few tenths of it:
            // taking the whole number made four times as many songs exact (500-set sample).
            var round = Math.Round(bpm);
            if (Math.Abs(bpm - round) <= roundBpmWithin)
                bpm = round;
        }

        var flux = odf.Flux;
        var frameRate = odf.FrameRate;
        var periodFrames = 60.0 * frameRate / bpm;
        var beatMs = 60_000.0 / bpm;

        var regionOffset = BestPhaseMs(flux, regionStart, regionEnd, periodFrames, odf);
        // Decided once per region and added to every window estimate below too, so drift tracking keeps it.
        if (region is not null)
            region.FoldOffsetMs = regionOffset;
        var halfBeatShift = BeatPhaseShiftMs(odf, regionStart, regionEnd, regionOffset, beatMs, region);
        if (halfBeatShift > 0)
            regionOffset += regionOffset >= halfBeatShift ? -halfBeatShift : halfBeatShift; // same phase, kept within the first beat
        var phase = Mod(regionOffset, beatMs);
        var regionStartMs = odf.FrameToMs(regionStart);
        var segStart = isFirst
            ? regionOffset
            : phase + Math.Ceiling((regionStartMs - phase) / beatMs) * beatMs;

        segments.Add(new TimingSegment(segStart, bpm, meter));
        if (region is not null)
        {
            region.Bpm = bpm;
            region.HalfBeatShifted = halfBeatShift > 0;
            region.OffsetMs = segStart;
        }
        // A refined BPM leaves no drift to correct, and re-anchoring then only moved stretches onto wrong phases
        // (fewer beats on the map's grid in the 500-set sample); it stays for a BPM given by hand. Long sections off
        // the grid are followed, with stricter rules, by PhaseShifts.
        if (regionEnd <= regionStart || refine)
            return;

        var driftTol = Math.Max(15.0, beatMs * driftFraction);
        if (region is not null)
            region.DriftToleranceMs = driftTol;
        var windowFrames = Math.Max(1, (int)(windowSeconds * frameRate));
        var stepFrames = Math.Max(1, (int)(stepSeconds * frameRate));

        // Continuous, smoothed phase tracking; only sustained drift triggers a re-anchor. Each window's phase is
        // unwrapped against the previous window's modulo half a beat, so a window whose off-beat folds stronger is
        // not read as drift, then smoothed (smoothing first would lag a real drift past what the unwrap can follow).
        var halfBeatMs = beatMs / 2.0;
        var curOffset = segStart;
        var anchorPhase = Mod(segStart, beatMs);
        var tracked = anchorPhase;
        var unwrapped = anchorPhase;
        var previousRaw = anchorPhase;
        var lastAnchorMs = double.NegativeInfinity;

        for (var c = regionStart + windowFrames / 2; c < regionEnd; c += stepFrames)
        {
            var s0 = Math.Max(regionStart, c - windowFrames / 2);
            var s1 = Math.Min(regionEnd, c + windowFrames / 2);
            var raw = Mod(BestPhaseMs(flux, s0, s1, periodFrames, odf) + halfBeatShift, beatMs);
            var centerMs = odf.FrameToMs(c);

            unwrapped += WrapHalf(raw - previousRaw, halfBeatMs);
            previousRaw = raw;
            tracked += Smoothing * (unwrapped - tracked);
            var drift = tracked - anchorPhase;

            var reanchor = Math.Abs(drift) > driftTol && centerMs - lastAnchorMs >= minSegmentSeconds * 1000.0;
            region?.DriftWindows.Add(new DriftWindowTrace(centerMs, raw, drift, reanchor));
            if (reanchor)
            {
                var beatHere = curOffset + Math.Round((centerMs - curOffset) / beatMs) * beatMs;
                var newOffset = beatHere + drift;
                segments.Add(new TimingSegment(newOffset, bpm, meter));
                curOffset = newOffset;
                anchorPhase = tracked;
                lastAnchorMs = centerMs;
            }
        }
    }

    /// <summary>Splits the song into tempo regions [startFrame, endFrame, bpm] by windowed tempo + change-point.</summary>
    /// <param name="windows">Filled with the tempo windows: their frames and their own (raw) tempo.</param>
    private IReadOnlyList<(int Start, int End, double Bpm)> DetectTempoRegions(
        OnsetEnvelope odf, double bpmPrior, TimingTrace? trace, List<(int Start, int End, double Bpm)> windows)
    {
        var m = odf.Flux.Length;
        var frameRate = odf.FrameRate;
        var win = Math.Max(1, (int)(TempoWindowSeconds * frameRate));
        var step = Math.Max(1, (int)(TempoStepSeconds * frameRate));
        if (m < win * 2)
        {
            trace?.RegionsFound.Add(new TempoRegionTrace(odf.FrameToMs(0), odf.FrameToMs(m), bpmPrior));
            return [(0, m, bpmPrior)];
        }

        // Windowed tempo, median-filtered, then octave-normalised SEQUENTIALLY (each toward the previous)
        // so an octave flip in one window does not register as a tempo change — only genuine within-octave
        // tempo shifts do.
        var centers = new List<int>();
        var raw = new List<double>();
        for (var c = win / 2; c < m; c += step)
        {
            var s0 = Math.Max(0, c - win / 2);
            var s1 = Math.Min(m, c + win / 2);
            var slice = new double[s1 - s0];
            Array.Copy(odf.Flux, s0, slice, 0, slice.Length);
            raw.Add(_tempo.Estimate(new OnsetEnvelope(slice, odf.SampleRate, odf.HopSize, odf.FrameSize)).Bpm);
            centers.Add(c);
            windows.Add((s0, s1, raw[^1]));
        }

        // Windowed tempo on real music is jittery: dense sections make autocorrelation lock onto a simple
        // metrical RATIO of the true tempo (½, ¾, 4/3, 3/2, 2…). Snap any window explained by such a ratio
        // of the song's dominant tempo back to it, so only a genuinely different tempo can start a region.
        var sm = MedianFilter3(raw);
        var nb = new double[sm.Length];
        for (var i = 0; i < sm.Length; i++)
            nb[i] = SnapToPriorMetrically(sm[i], bpmPrior);
        if (trace is not null)
            for (var i = 0; i < nb.Length; i++)
                trace.TempoWindows.Add(new TempoWindowTrace(odf.FrameToMs(centers[i]), raw[i], sm[i], nb[i]));

        // A region's tempo is the MEDIAN of its windows: a mean is dragged off by the odd window that strayed
        // without becoming a confirmed change, and even a fraction of a BPM off makes the grid drift.
        var regions = new List<(int Start, int End, double Bpm)>();
        var regionStartIdx = 0;
        var region = new List<double> { nb[0] };
        for (var i = 1; i < nb.Length; i++)
        {
            var level = Median(region);
            if (Math.Abs(nb[i] - level) > bpmChangeThreshold && IsSustainedChange(nb, i, level))
            {
                regions.Add((regionStartIdx == 0 ? 0 : centers[regionStartIdx], centers[i], level));
                regionStartIdx = i;
                region.Clear();
            }
            region.Add(nb[i]);
        }
        regions.Add((regionStartIdx == 0 ? 0 : centers[regionStartIdx], m, Median(region)));
        trace?.RegionsFound.AddRange(regions.Select(r => new TempoRegionTrace(odf.FrameToMs(r.Start), odf.FrameToMs(r.End), r.Bpm)));
        return MergeExplainedRegions(odf, regions);
    }

    /// <summary>
    /// Windowed tempo is fooled by intros and breakdowns without a clear beat, and by passages that stress a ratio of
    /// the tempo, so some regions it finds are the neighbouring tempo in disguise. Over a whole region the evidence is
    /// clearer: a region whose beat lines up at its neighbour's tempo at least <see cref="MergeFraction"/> as well as
    /// at its own (autocorrelation over 8 beats) is merged into that neighbour, best-explained first. On a 1,009-song
    /// osu! sample this put the map's beats on our grid 75.7% of the time instead of 74.9% (maps at 90% or more:
    /// 2,304 → 2,422 of 3,574); 0.8–1.05 all did about as well.
    /// </summary>
    internal static List<(int Start, int End, double Bpm)> MergeExplainedRegions(OnsetEnvelope odf, List<(int Start, int End, double Bpm)> regions)
    {
        while (regions.Count > 1)
        {
            int bestI = -1, bestJ = -1;
            var bestRatio = MergeFraction;
            for (var i = 0; i < regions.Count; i++)
            {
                var own = RegionBeatStrength(odf, regions[i], regions[i].Bpm);
                foreach (var j in (ReadOnlySpan<int>)[i - 1, i + 1])
                {
                    if (j < 0 || j >= regions.Count)
                        continue;
                    var theirs = RegionBeatStrength(odf, regions[i], regions[j].Bpm);
                    var ratio = own <= 0 ? double.PositiveInfinity : theirs / own;
                    if (ratio >= bestRatio && (bestI < 0 || ratio > bestRatio))
                        (bestI, bestJ, bestRatio) = (i, j, ratio);
                }
            }
            if (bestI < 0)
                break;
            var (lo, hi) = (Math.Min(bestI, bestJ), Math.Max(bestI, bestJ));
            regions[lo] = (regions[lo].Start, regions[hi].End, regions[bestJ].Bpm);
            regions.RemoveAt(hi);
        }
        return regions;
    }

    private static double RegionBeatStrength(OnsetEnvelope odf, (int Start, int End, double Bpm) region, double bpm)
    {
        const int beats = 8;
        var start = Math.Max(0, region.Start);
        var end = Math.Min(odf.Flux.Length, region.End);
        return TempoEstimator.BeatStrength(odf.Flux.AsSpan(start, end - start), 60.0 * odf.FrameRate / bpm, beats);
    }

    /// <summary>A change is real only if it departs the old level and the next windows agree on the new level.</summary>
    private bool IsSustainedChange(double[] nb, int i, double oldMean)
    {
        if (i + minStableWindows - 1 >= nb.Length)
            return false;
        for (var k = 0; k < minStableWindows; k++)
        {
            if (Math.Abs(nb[i + k] - oldMean) <= bpmChangeThreshold)
                return false; // a window that snapped back to the old level ⇒ jitter, not a change
            if (Math.Abs(nb[i + k] - nb[i]) > BpmTolerance)
                return false; // the new windows disagree ⇒ not a stable new level
        }
        return true;
    }

    /// <summary>Best beat-phase offset (ms) over a frame window, by folding the flux into one beat period.</summary>
    private static double BestPhaseMs(double[] flux, int start, int end, double periodFrames, OnsetEnvelope odf)
    {
        var p = Math.Max(1, (int)Math.Ceiling(periodFrames));
        var fold = new double[p];
        for (var i = Math.Max(0, start); i < Math.Min(flux.Length, end); i++)
            fold[(int)Math.Round(i % periodFrames) % p] += flux[i];

        var best = 0;
        for (var b = 1; b < p; b++)
            if (fold[b] > fold[best])
                best = b;

        var refined = PeakInterpolation.Refine(fold, best, 0, p - 1);
        if (refined < 0.0)
            refined += p;

        return odf.FrameToMs(refined);
    }

    /// <summary>
    /// The flux fold can lock onto the off-beat, half a beat away, when hi-hats dominate it. This returns half a beat
    /// when the other phase has more of the evidence for the beat, else 0. Votes for the other phase are positive:
    /// <list type="bullet">
    /// <item>The beat is where the drums and voice attack. Each of bands 1–4 of 6 (about 130 Hz–7.8 kHz at the timing
    /// analysis' resolution) votes the log of its attacks on the other phase over those on this one. Sub-bass rumble
    /// and the top band (hi-hats, as often off the beat as on it) are left out. Every band has the same say however
    /// loud it is: summing their attacks let the loudest decide, and a hardbass song with its kick body on the beat and
    /// its hats and upper mids on the off-beat came out a 2% tie, on the off-beat.</item>
    /// <item>Songs and sections start on a beat: the song's first strong onset (±<see cref="FirstOnsetWeight"/>) and
    /// its <see cref="SectionStarts"/> biggest rises in loudness (±1 between them) vote for the phase they are nearer.
    /// They decide when the bands come out close.</item>
    /// </list>
    /// With the map's BPM given, on the 3,338 single-tempo timings of the 15,974-map corpus whose fold sat on the beat
    /// or the off-beat, summed attacks picked the wrong half for 165, band votes for 136, band and start votes for 90
    /// (about as good with a start vote's weight halved or raised by half, or with 8 or 32 section starts). Without
    /// band energies it never shifts.
    /// </summary>
    internal static double BeatPhaseShiftMs(OnsetEnvelope odf, int start, int end, double offsetMs, double beatMs, RegionTrace? trace = null)
    {
        if (odf.BandCount < 2)
            return 0.0;
        var other = offsetMs + beatMs / 2.0;
        var vote = 0.0;
        var bands = new List<double>();
        for (var band = 1; band <= Math.Min(4, odf.BandCount - 1); band++)
        {
            var bandVote = Math.Log((BandAttacks(odf, start, end, other, beatMs, band) + Tiny) / (BandAttacks(odf, start, end, offsetMs, beatMs, band) + Tiny));
            vote += bandVote;
            bands.Add(bandVote);
        }
        var first = FirstOnsetWeight * FirstOnsetVote(odf, start, end, offsetMs, beatMs);
        vote += first;
        var sections = SectionStartVote(odf, start, end, offsetMs, beatMs);
        vote += sections;
        if (trace is not null)
        {
            trace.BandVotes = bands;
            trace.FirstOnsetVote = first;
            trace.SectionStartVote = sections;
            trace.Vote = vote;
        }
        return vote > 0 ? beatMs / 2.0 : 0.0;
    }

    private const double Tiny = 1e-6; // so a band silent on both phases votes 0
    private const double FirstOnsetWeight = 0.5;
    private const int SectionStarts = 16;

    /// <summary>Sums, over the beats in [<paramref name="start"/>, <paramref name="end"/>), the strongest rise of <paramref name="band"/>'s energy within ±2 frames.</summary>
    private static double BandAttacks(OnsetEnvelope odf, int start, int end, double offsetMs, double beatMs, int band)
    {
        const int reach = 2;
        var score = 0.0;
        var last = Math.Min(end, odf.Count) - 1;
        foreach (var centre in BeatFrames(odf, start, end, offsetMs, beatMs))
        {
            var best = 0.0;
            for (var f = Math.Max(1, centre - reach); f <= Math.Min(last, centre + reach); f++)
                best = Math.Max(best, odf.BandEnergy(f, band) - odf.BandEnergy(f - 1, band));
            score += best;
        }
        return score;
    }

    /// <summary>The frames of the beats in [<paramref name="start"/>, <paramref name="end"/>) of a grid at <paramref name="offsetMs"/>.</summary>
    private static IEnumerable<int> BeatFrames(OnsetEnvelope odf, int start, int end, double offsetMs, double beatMs)
    {
        var beatFrames = beatMs / 1000.0 * odf.FrameRate;
        var frame = (offsetMs / 1000.0 * odf.SampleRate - odf.FrameSize / 2.0) / odf.HopSize; // inverse of FrameToMs
        frame += Math.Ceiling((start - frame) / beatFrames) * beatFrames;
        var last = Math.Min(end, odf.Count) - 1;
        for (; frame < last; frame += beatFrames)
            yield return (int)Math.Round(frame);
    }

    /// <summary>
    /// −1 when the first onset of [<paramref name="start"/>, <paramref name="end"/>) reaching a fifth of its 99th
    /// percentile flux (its peak within 3 frames) is nearer the beats at <paramref name="offsetMs"/>, +1 when nearer the
    /// other phase, 0 for a silent stretch.
    /// </summary>
    private static double FirstOnsetVote(OnsetEnvelope odf, int start, int end, double offsetMs, double beatMs)
    {
        start = Math.Max(0, start);
        end = Math.Min(end, odf.Count);
        if (end <= start)
            return 0.0;
        var sorted = odf.Flux[start..end];
        Array.Sort(sorted);
        var threshold = sorted[(int)(sorted.Length * 0.99)] * 0.2;
        if (threshold <= 0)
            return 0.0;
        for (var f = start; f < end; f++)
        {
            if (odf.Flux[f] < threshold)
                continue;
            var peak = f;
            for (var g = f + 1; g < Math.Min(end, f + 4); g++)
                if (odf.Flux[g] > odf.Flux[peak])
                    peak = g;
            return Math.Abs(WrapHalf(odf.FrameToMs(peak) - offsetMs, beatMs)) < beatMs / 4 ? -1.0 : 1.0;
        }
        return 0.0;
    }

    /// <summary>
    /// Where sections start: the <see cref="SectionStarts"/> biggest rises of the mean log energy (all bands) from the
    /// beat before a frame to the beat after it, each a local maximum within a beat. Returns how many more of them are
    /// nearer the other phase than the beats at <paramref name="offsetMs"/>, as a share of them all (−1 to 1).
    /// </summary>
    private static double SectionStartVote(OnsetEnvelope odf, int start, int end, double offsetMs, double beatMs)
    {
        start = Math.Max(0, start);
        end = Math.Min(end, odf.Count);
        var n = end - start;
        var w = Math.Max(2, (int)Math.Round(beatMs / 1000.0 * odf.FrameRate));
        if (n < 3 * w)
            return 0.0;

        var cumulative = new double[n + 1]; // running sum of the log energy
        for (var i = 0; i < n; i++)
        {
            var energy = 0.0;
            for (var b = 0; b < odf.BandCount; b++)
                energy += odf.BandEnergy(start + i, b);
            cumulative[i + 1] = cumulative[i] + Math.Log(energy + 1e-3);
        }
        var rise = new double[n];
        for (var c = w; c + w <= n; c++)
            rise[c] = (cumulative[c + w] - cumulative[c] - (cumulative[c] - cumulative[c - w])) / w;

        var peaks = new List<(double Rise, int Frame)>();
        for (var f = w; f + w < n; f++)
        {
            var isPeak = rise[f] > 0;
            for (var g = Math.Max(0, f - w); g <= Math.Min(n - 1, f + w) && isPeak; g++)
                if (rise[g] > rise[f] || (rise[g] == rise[f] && g < f))
                    isPeak = false;
            if (isPeak)
                peaks.Add((rise[f], f));
        }

        double here = 0, other = 0;
        foreach (var (_, f) in peaks.OrderByDescending(p => p.Rise).Take(SectionStarts))
        {
            if (Math.Abs(WrapHalf(odf.FrameToMs(start + f) - offsetMs, beatMs)) < beatMs / 4)
                here++;
            else
                other++;
        }
        return (other - here) / Math.Max(1, here + other);
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToArray();
        var mid = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private static double[] MedianFilter3(IReadOnlyList<double> x)
    {
        var y = new double[x.Count];
        for (var i = 0; i < x.Count; i++)
        {
            double a = x[Math.Max(0, i - 1)], b = x[i], c = x[Math.Min(x.Count - 1, i + 1)];
            y[i] = a + b + c - Math.Max(a, Math.Max(b, c)) - Math.Min(a, Math.Min(b, c)); // median of three
        }
        return y;
    }

    private static readonly double[] MetricalRatios = [1.0, 0.5, 2.0, 2.0 / 3.0, 1.5, 0.75, 4.0 / 3.0, 1.0 / 3.0, 3.0];

    /// <summary>
    /// If <paramref name="bpm"/> is within ~3% of a simple metrical ratio of <paramref name="prior"/> it is a
    /// subdivision/grouping artifact of the same tempo ⇒ returns <paramref name="prior"/>. Otherwise it is a
    /// genuinely different tempo ⇒ returns it, octave-normalised toward the prior.
    /// </summary>
    private static double SnapToPriorMetrically(double bpm, double prior)
    {
        if (bpm <= 0 || prior <= 0)
            return bpm;

        var bestErr = double.MaxValue;
        foreach (var r in MetricalRatios)
        {
            var err = Math.Abs(bpm - prior * r);
            if (err < bestErr)
                bestErr = err;
        }
        return bestErr <= prior * 0.03 ? prior : OctaveToward(bpm, prior);
    }

    /// <summary>Multiplies/divides <paramref name="bpm"/> by 2 until it is within √2 of <paramref name="reference"/>.</summary>
    private static double OctaveToward(double bpm, double reference)
    {
        if (bpm <= 0 || reference <= 0)
            return bpm;
        const double root2 = 1.4142135623730951;
        while (bpm < reference / root2)
            bpm *= 2.0;
        while (bpm > reference * root2)
            bpm /= 2.0;
        return bpm;
    }

    private static double Mod(double x, double m) => ((x % m) + m) % m;

    private static double WrapHalf(double x, double m)
    {
        var r = Mod(x, m);
        return r > m / 2.0 ? r - m : r;
    }
}
