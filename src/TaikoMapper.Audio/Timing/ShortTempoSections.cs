using TaikoMapper.Audio.Onsets;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Audio.Timing;

/// <summary>
/// Finds short sections at another steady tempo inside a tempo region, and gives each its own timing point. The tempo
/// regions (<see cref="TimingAnalyzer.AnalyzeMultiTempo"/>) need three 8 s windows a few seconds apart to agree on a
/// tempo, so a section shorter than about 16 s keeps its region's tempo: in D-Frek's "Can Can (Frenchcore Version)", the
/// build-up before the drop runs at 190.5 BPM for 8 s in a 200 BPM song, and its hits slid a beat off the grid by the
/// drop. Mappers give such a section its own timing point.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><b>Search.</b> For each tempo from 0.82× to 1.22× the region's (but not within 2% of it) and each phase, a
/// grid's beats are scored on the normalised onset function against the region's tempo there (over nine beats, at its
/// best phase there, so a section merely on another beat stays the region's); the stretch where it does best (a
/// maximum-sum run of the per-beat differences, each less a small cost) is a candidate.</item>
/// <item><b>Kept only if clearly better.</b> Refined in tempo and phase, the candidate must cover enough beats, sit
/// well up the onset function on its own beats, and clearly above the region's tempo there at its best phase.</item>
/// <item><b>Timing points.</b> The section's tempo from its first beat; the region's grid resumes at its first beat
/// after the section's last (or not, when the section runs to the region's end). The search is repeated outside the
/// sections tried. Timing points in a row at the same tempo, as <see cref="PhaseShifts"/> leaves them, are one region,
/// and the one in force after a section is the grid that resumes.</item>
/// </list>
/// Scored by the share of a human map's beats within 20 ms of our grid: on the 136 corpus sets whose maps have a 4–30 s
/// section at another tempo, 59.8% → 62.4% (165 maps better, 5 worse); on the 500-set sample, 86.2% → 86.8% (101 better,
/// 33 worse); on the 72 sets that re-phase a section, 67.2% → 67.7%. Sections of at least 16 beats and 4 s scored lower
/// (62.0%, 86.8%, 67.4%) with fewer maps worse. Also requiring the section to fit better than ¾, ⅔, 4/3 and 3/2 of its
/// tempo only took sections the maps agree with.
/// </remarks>
internal static class ShortTempoSections
{
    private const double MinRatio = 0.82;       // the slowest section tempo tried, against the region's
    private const double MaxRatio = 1.22;       // the fastest
    private const double SameTempo = 0.02;      // tempos within 2% of the region's are the region's own
    private const double TempoStep = 0.0008;    // log tempo step of the coarse search
    private const int Reach = 3;                // frames either side of a beat for its peak, in the coarse search
    private const int PeakReach = 2;            // and when scoring a section
    private const double PhaseStep = 2;         // frames, in the coarse search
    private const double BeatCost = 0.4;        // what each beat costs in the run (z)
    private const int MinBeats = 8;             // two bars
    private const double MinSeconds = 3;
    private const double MinGain = 0.6;         // the section's beats over the region's grid there (mean z)
    private const double MinFit = 1.0;          // the section's beats on the onset function (mean z)
    private const int MaxSections = 4;          // per region
    private const int LocalBeats = 4;           // the region's tempo is judged over this many beats either side

    /// <param name="segments">The song's timing points, in order.</param>
    /// <returns>The timing points with any short sections at another tempo split off; <paramref name="segments"/> itself when none are.</returns>
    public static IReadOnlyList<TimingSegment> Follow(OnsetEnvelope odf, IReadOnlyList<TimingSegment> segments, TimingTrace? trace)
    {
        ArgumentNullException.ThrowIfNull(odf);
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0 || odf.Count < 2)
            return segments;

        var z = TempoRamps.Normalize(odf);
        var peaks = SlidingMax(z, Reach);
        var result = new List<TimingSegment>();
        var changed = false;
        for (var i = 0; i < segments.Count;)
        {
            // Timing points in a row at the same tempo (sections on another beat) are searched as one region.
            var j = i + 1;
            while (j < segments.Count && segments[j].Bpm == segments[i].Bpm)
                j++;
            var run = segments.Skip(i).Take(j - i).ToList();
            var fromMs = i == 0 ? Math.Min(odf.FrameToMs(0), segments[i].StartMs) : segments[i].StartMs;
            var toMs = j < segments.Count ? segments[j].StartMs : odf.FrameToMs(odf.Count - 1);
            var pieces = Split(odf, z, peaks, run, fromMs, toMs, trace);
            changed |= !pieces.SequenceEqual(run);
            result.AddRange(pieces);
            i = j;
        }
        return changed ? result : segments;
    }

    private sealed record Section(double FirstBeat, double LastBeat, double Period, double Gain, double Fit, int Beats);

    /// <param name="run">Timing points in a row at the same tempo: the region searched.</param>
    private static List<TimingSegment> Split(
        OnsetEnvelope odf, double[] z, double[] peaks, List<TimingSegment> run, double fromMs, double toMs, TimingTrace? trace)
    {
        var segment = run[0];
        var period = segment.BeatLengthMs * odf.FrameRate / 1000.0;
        var from = Math.Max(0.0, FrameOf(odf, fromMs));
        var to = Math.Min(odf.Count - 1.0, FrameOf(odf, toMs));
        if (period < 8 || to - from < 1.5 * MinBeats * period)
            return run;
        var grid = FrameOf(odf, segment.StartMs);

        // What a beat at each frame scores against the region's tempo there: its peak, less how well the region's tempo
        // does over the beats around it at its best phase there (a section merely on another beat at the same tempo is
        // the region's tempo, not another), less what the beat costs. Frames in a section already tried are masked.
        var first = (int)Math.Floor(from);
        var last = (int)Math.Ceiling(to);
        var score = new double[last - first + 1];
        var masked = new bool[score.Length];
        var local = LocalFit(peaks, from, to, period, grid);
        for (var f = first; f <= last; f++)
            score[f - first] = (f >= 0 && f < peaks.Length ? peaks[f] : 0) - local((double)f) - BeatCost;

        var sections = new List<Section>();
        for (var n = 0; n < MaxSections; n++)
        {
            var found = Search(z, score, masked, first, from, to, period);
            if (found is null)
                break;
            var accepted = found.Beats >= MinBeats && (found.LastBeat - found.FirstBeat) / odf.FrameRate >= MinSeconds
                && found.Gain >= MinGain && found.Fit >= MinFit;
            trace?.ShortTempos.Add(new ShortTempoTrace(
                odf.FrameToMs(found.FirstBeat), odf.FrameToMs(found.LastBeat), 60.0 * odf.FrameRate / found.Period,
                found.Gain, found.Fit, accepted));
            for (var f = Math.Max(first, (int)(found.FirstBeat - found.Period)); f <= Math.Min(last, (int)(found.LastBeat + found.Period) + 1); f++)
                masked[f - first] = true;
            if (accepted)
                sections.Add(found);
        }
        if (sections.Count == 0)
            return run;

        var beatMs = segment.BeatLengthMs;
        var pieces = new List<TimingSegment>(run);
        foreach (var s in sections)
        {
            var startMs = odf.FrameToMs(s.FirstBeat);
            var opens = s.FirstBeat - from < period;   // the region opens with the section
            // The region's grid in force after the section resumes on its first beat half a section beat or more after
            // the section's last.
            var afterMs = odf.FrameToMs(s.LastBeat + s.Period / 2);
            var after = run.FindLast(p => p.StartMs <= afterMs);
            if (after == default)
                after = run[0];
            var resumeMs = after.StartMs + Math.Ceiling((afterMs - after.StartMs) / beatMs) * beatMs;
            var nextMs = run.Where(p => p.StartMs > afterMs).Select(p => p.StartMs).DefaultIfEmpty(double.PositiveInfinity).First();
            // The region's timing points inside the section give way to it.
            pieces.RemoveAll(p => p.Bpm == segment.Bpm && p.StartMs < resumeMs && (p.StartMs >= startMs || (opens && p == pieces[0])));
            pieces.Add(new TimingSegment(startMs, 60.0 * odf.FrameRate / s.Period, segment.BeatsPerMeasure));
            if (resumeMs < odf.FrameToMs(to - period) && nextMs - resumeMs >= beatMs)
                pieces.Add(new TimingSegment(resumeMs, after.Bpm, after.BeatsPerMeasure));
        }
        return [.. pieces.OrderBy(p => p.StartMs)];
    }

    /// <summary>
    /// How well the region's tempo does around each of its beats, over <see cref="LocalBeats"/> beats either side, at its
    /// best phase there: the mean peak on those beats, by frame.
    /// </summary>
    private static Func<double, double> LocalFit(double[] peaks, double from, double to, double period, double grid)
    {
        var j0 = (int)Math.Floor((from - grid) / period) - LocalBeats;
        var j1 = (int)Math.Ceiling((to - grid) / period) + LocalBeats;
        var phases = (int)Math.Ceiling(period / PhaseStep);
        var local = new double[j1 - j0 + 1];
        for (var j = j0; j <= j1; j++)
        {
            var top = double.NegativeInfinity;
            for (var m = 0; m < phases; m++)
            {
                var sum = 0.0;
                for (var k = j - LocalBeats; k <= j + LocalBeats; k++)
                    sum += Peak(peaks, grid + k * period + m * PhaseStep);
                top = Math.Max(top, sum);
            }
            local[j - j0] = top / (2 * LocalBeats + 1);
        }
        return f => local[Math.Clamp((int)Math.Round((f - grid) / period) - j0, 0, local.Length - 1)];
    }

    /// <summary>
    /// The best stretch, outside the masked frames, where a grid at another tempo beats the region's: a coarse search
    /// over tempos and phases on <paramref name="score"/> (from frame <paramref name="origin"/>), then refined on the onset
    /// function. Null when no stretch does better than the beats it costs.
    /// </summary>
    private static Section? Search(double[] z, double[] score, bool[] masked, int origin, double from, double to, double period)
    {
        var best = double.NegativeInfinity;
        double bestPeriod = 0, bestFirst = 0, bestLast = 0;
        var lo = Math.Log(MinRatio);
        var hi = Math.Log(MaxRatio);
        for (var lr = lo; lr <= hi; lr += TempoStep)
        {
            if (Math.Abs(lr) < SameTempo)
                continue;
            var p = period / Math.Exp(lr);
            for (var phase = 0.0; phase < p; phase += PhaseStep)
            {
                var sum = 0.0;
                var runStart = -1.0;
                for (var f = from + phase; f < to; f += p)
                {
                    var i = (int)(f + 0.5) - origin;
                    if (masked[i])
                    {
                        sum = 0;
                        runStart = -1;
                        continue;
                    }
                    var d = score[i];
                    if (sum <= 0)
                    {
                        sum = d;
                        runStart = f;
                    }
                    else
                        sum += d;
                    if (sum > best)
                    {
                        best = sum;
                        bestPeriod = p;
                        bestFirst = runStart;
                        bestLast = f;
                    }
                }
            }
        }
        if (best <= 0)
            return null;

        // Refine the tempo and phase over the stretch, on the onset function's own peaks.
        var beats = (int)Math.Round((bestLast - bestFirst) / bestPeriod);
        double fineFirst = bestFirst, finePeriod = bestPeriod, fineFit = double.NegativeInfinity;
        for (var dp = -2 * TempoStep; dp <= 2 * TempoStep + 1e-12; dp += TempoStep / 8)
        {
            var p = bestPeriod * Math.Exp(dp);
            for (var shift = -PhaseStep - Reach; shift <= PhaseStep + Reach; shift += 0.5)
            {
                // Anchored mid-stretch, so a tempo change doesn't move the middle.
                var mid = bestFirst + beats / 2 * bestPeriod + shift;
                var first = mid - beats / 2 * p;
                var fit = Mean(z, Enumerable.Range(0, beats + 1).Select(k => first + k * p));
                if (fit > fineFit)
                {
                    fineFit = fit;
                    fineFirst = first;
                    finePeriod = p;
                }
            }
        }
        var last = fineFirst + beats * finePeriod;
        var gain = fineFit - BestFold(z, fineFirst, last, period);
        return new Section(fineFirst, last, finePeriod, gain, fineFit, beats + 1);
    }

    /// <summary>The region's tempo over [<paramref name="first"/>, <paramref name="last"/>] at its best phase there.</summary>
    private static double BestFold(double[] z, double first, double last, double period)
    {
        var best = double.NegativeInfinity;
        for (var phase = 0.0; phase < period; phase += 1)
        {
            var frames = new List<double>();
            for (var f = first + phase; f <= last; f += period)
                frames.Add(f);
            best = Math.Max(best, Mean(z, frames));
        }
        return best;
    }

    /// <summary>The mean over <paramref name="frames"/> of the onset function's peak within <see cref="PeakReach"/> frames.</summary>
    private static double Mean(double[] z, IEnumerable<double> frames)
    {
        var sum = 0.0;
        var n = 0;
        foreach (var f in frames)
        {
            var c = (int)Math.Round(f);
            var best = double.NegativeInfinity;
            for (var d = -PeakReach; d <= PeakReach; d++)
                if (c + d >= 0 && c + d < z.Length)
                    best = Math.Max(best, z[c + d]);
            sum += double.IsFinite(best) ? best : 0;
            n++;
        }
        return n == 0 ? 0 : sum / n;
    }

    private static double Peak(double[] peaks, double frame)
    {
        var f = (int)Math.Round(frame);
        return f >= 0 && f < peaks.Length ? peaks[f] : 0;
    }

    /// <summary>Each frame's maximum over ±<paramref name="reach"/> frames.</summary>
    private static double[] SlidingMax(double[] x, int reach)
    {
        var result = new double[x.Length];
        for (var i = 0; i < x.Length; i++)
        {
            var best = double.NegativeInfinity;
            for (var d = Math.Max(0, i - reach); d <= Math.Min(x.Length - 1, i + reach); d++)
                best = Math.Max(best, x[d]);
            result[i] = best;
        }
        return result;
    }

    private static double FrameOf(OnsetEnvelope odf, double ms) => (ms - odf.FrameToMs(0)) * odf.FrameRate / 1000.0;
}
