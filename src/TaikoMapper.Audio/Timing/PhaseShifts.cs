using TaikoMapper.Audio.Onsets;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Audio.Timing;

/// <summary>
/// Finds sections that keep the song's tempo but not its beat, and gives each its own timing point. A song's offset is
/// where its beats fold strongest over the whole of it, so a long section whose beat sits elsewhere is mapped off the
/// beat: in D-Frek's "Can Can (Frenchcore Version)", the intro's hits come a third of a beat after the drop's grid for
/// 30 s, and the notes there all landed a third of a beat early. Mappers give such a section a timing point of its own
/// at the same BPM (72 of 4,344 corpus sets, for 10 s or more). A grid whose tempo is a little off drifts off the beat
/// the same way, a section at a time, and is followed the same way.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><b>Windows.</b> The onset function is folded into one beat over windows of four bars, a bar apart. Where a
/// window folds strongest, against the segment's grid, is its shift.</item>
/// <item><b>Runs.</b> Windows in a row that agree on a shift of at least a tenth of a beat, each folding clearly stronger
/// there than on the grid, make a run (bridging up to two stray windows); one covering eight bars or more is a candidate
/// section. A shift of about half a
/// beat is left alone: hi-hats and off-beat basses fold there in sections that keep the beat, and the half-beat vote
/// (<see cref="TimingAnalyzer.BeatPhaseShiftMs"/>) already weighs the off-beat for the whole region.</item>
/// <item><b>Kept only if clearly better.</b> Over the section, the onset function's peaks on the shifted beats must be
/// well above those on the grid's. The section's own half-beat vote then decides between its fold and the other half.</item>
/// <item><b>Edges.</b> Between the last window on the grid (or the section before) and the first in the section, and
/// back, the change is put at the beat that best splits the peaks: on the grid's beats before it, on the section's from
/// it. A section shorter than eight bars between its edges is dropped.</item>
/// </list>
/// Scored by the share of a human map's beats within 20 ms of our grid: on the 72 corpus sets whose maps re-phase a
/// section, 59.9% → 67.2% (maps at 90% or more: 47 → 74 of 179, none worse); on the 500-set sample, 84.8% → 86.2%
/// (1,419 → 1,438 of 1,847; five maps a point worse). Leaving alone shifts that kept moving one way, as a tempo slightly
/// off makes them, scored 85.9%: following them helped more than it harmed.
/// </remarks>
internal static class PhaseShifts
{
    private const double WindowBeats = 16;      // four bars
    private const double StepBeats = 4;         // a bar
    private const double MinShift = 0.1;        // of a beat: smaller shifts are within a grid's tolerance at most tempos
    private const double Agree = 0.05;          // the windows of a run agree on their shift within this (of a beat)
    private const double WindowContrast = 1.3;  // a window's fold at its shift over its fold on the grid
    private const double MinRunBeats = 32;      // eight bars
    private const double MinGain = 1.5;         // the section's peaks on its beats over those on the grid's
    private const double HalfBeatBand = 0.08;   // shifts within this (of a beat) of half a beat are left alone
    private const int PeakReach = 2;            // frames either side of a beat for its peak
    private const int MaxBridge = 2;            // windows on the grid or unclear that a run may bridge

    /// <param name="segments">The song's timing points, in order.</param>
    /// <returns>The timing points with any shifted sections split off; <paramref name="segments"/> itself when none are.</returns>
    public static IReadOnlyList<TimingSegment> Follow(OnsetEnvelope odf, IReadOnlyList<TimingSegment> segments, TimingTrace? trace)
    {
        ArgumentNullException.ThrowIfNull(odf);
        ArgumentNullException.ThrowIfNull(segments);
        if (segments.Count == 0 || odf.Count == 0)
            return segments;

        var result = new List<TimingSegment>();
        var changed = false;
        for (var i = 0; i < segments.Count; i++)
        {
            var fromMs = i == 0 ? Math.Min(0.0, segments[i].StartMs) : segments[i].StartMs;
            var toMs = i + 1 < segments.Count ? segments[i + 1].StartMs : odf.FrameToMs(odf.Count);
            var pieces = Split(odf, segments[i], fromMs, toMs, isFirst: i == 0, trace);
            changed |= pieces.Count > 1 || pieces[0] != segments[i];
            result.AddRange(pieces);
        }
        return changed ? result : segments;
    }

    private readonly record struct Window(double Center, double Shift, double Contrast);

    private enum Kind { OnGrid, Shifted, Unclear }

    /// <summary>A candidate section: windows [First, Last] (inclusive) and the shift they agree on.</summary>
    private sealed record Run(int First, int Last, double Shift)
    {
        public double Gain { get; set; }
        public bool Accepted { get; set; }
    }

    private static List<TimingSegment> Split(OnsetEnvelope odf, TimingSegment segment, double fromMs, double toMs, bool isFirst, TimingTrace? trace)
    {
        var beatMs = segment.BeatLengthMs;
        var period = FrameOf(odf, segment.StartMs + beatMs) - FrameOf(odf, segment.StartMs);
        var from = Math.Max(0.0, FrameOf(odf, fromMs));
        var to = Math.Min(odf.Count, FrameOf(odf, toMs));
        if (period < 8 || to - from < (MinRunBeats + WindowBeats) * period)
            return [segment];
        var grid = FrameOf(odf, segment.StartMs); // a beat of the segment's grid, in frames

        var windows = Windows(odf.Flux, from, to, period, grid);
        var kinds = windows.Select(KindOf).ToArray();
        var runs = Runs(windows, kinds);
        if (runs.Count == 0)
            return [segment];

        foreach (var run in runs)
        {
            var runFrom = windows[run.First].Center - WindowBeats * period / 2;
            var runTo = windows[run.Last].Center + WindowBeats * period / 2;
            run.Gain = PeakSum(odf.Flux, runFrom, runTo, grid + run.Shift * period, period) / Math.Max(1e-9, PeakSum(odf.Flux, runFrom, runTo, grid, period));
            run.Accepted = runTo - runFrom >= MinRunBeats * period && run.Gain >= MinGain
                && !IsHalfBeat(run.Shift);
        }

        var pieces = new List<TimingSegment> { segment };
        var previousEnd = (double?)null;
        var accepted = runs.Where(r => r.Accepted).ToList();
        for (var r = 0; r < accepted.Count; r++)
        {
            var run = accepted[r];
            var shift = run.Shift;
            var runFrom = windows[run.First].Center - WindowBeats * period / 2;
            var runTo = windows[run.Last].Center + WindowBeats * period / 2;
            if (TimingAnalyzer.BeatPhaseShiftMs(odf, (int)runFrom, (int)runTo, odf.FrameToMs(grid + shift * period), beatMs) > 0)
                shift = Wrap(shift + 0.5);
            var section = grid + shift * period;

            // Its edges: between the run and the nearest window on the grid (or the section before or after) either side.
            var lastOnGrid = Enumerable.Range(0, run.First).Reverse().Where(k => kinds[k] == Kind.OnGrid).Select(k => windows[k].Center).DefaultIfEmpty(from).First();
            var lo = Math.Max(lastOnGrid, previousEnd ?? from);
            var firstOnGrid = Enumerable.Range(run.Last + 1, windows.Count - run.Last - 1).Where(k => kinds[k] == Kind.OnGrid).Select(k => windows[k].Center).DefaultIfEmpty(to).First();
            var hi = r + 1 < accepted.Count ? Math.Min(firstOnGrid, windows[accepted[r + 1].First].Center) : firstOnGrid;
            var start = Edge(odf.Flux, lo, windows[run.First].Center, grid, section, period, previousEnd is null && lo <= from ? from : null);
            var end = hi >= to ? to : Edge(odf.Flux, windows[run.Last].Center, hi, section, grid, period, floor: null);
            var kept = Math.Abs(shift) >= MinShift && end - start >= MinRunBeats * period;
            trace?.PhaseShifts.Add(new PhaseShiftTrace(odf.FrameToMs(start), odf.FrameToMs(end), shift * beatMs, run.Gain, kept));
            if (!kept)
                continue;

            if (start <= from)
                pieces[0] = new TimingSegment(
                    isFirst ? Mod(odf.FrameToMs(section), beatMs) : odf.FrameToMs(FirstBeatAtOrAfter(section, period, from)),
                    segment.Bpm, segment.BeatsPerMeasure);
            else
                pieces.Add(new TimingSegment(odf.FrameToMs(start), segment.Bpm, segment.BeatsPerMeasure));
            if (end < to)
                pieces.Add(new TimingSegment(odf.FrameToMs(end), segment.Bpm, segment.BeatsPerMeasure));
            previousEnd = end;
        }
        foreach (var run in runs.Where(r => !r.Accepted))
            trace?.PhaseShifts.Add(new PhaseShiftTrace(
                odf.FrameToMs(windows[run.First].Center - WindowBeats * period / 2), odf.FrameToMs(windows[run.Last].Center + WindowBeats * period / 2),
                run.Shift * beatMs, run.Gain, false));

        // A section less than a bar after another leaves no room for the grid between them.
        for (var k = pieces.Count - 1; k > 0; k--)
            if (pieces[k].StartMs - pieces[k - 1].StartMs < segment.BeatsPerMeasure * beatMs)
                pieces.RemoveAt(k - 1);
        return pieces;
    }

    private static bool IsHalfBeat(double shift) => Math.Abs(Math.Abs(shift) - 0.5) <= HalfBeatBand;

    private static Kind KindOf(Window w) =>
        Math.Abs(w.Shift) < MinShift ? Kind.OnGrid : w.Contrast >= WindowContrast ? Kind.Shifted : Kind.Unclear;

    /// <summary>
    /// Shifted windows that agree with the run's first, bridging up to <see cref="MaxBridge"/> other windows in a row (a
    /// stray window on the grid or unclear inside a section); more than that, or a window shifted elsewhere, ends the run.
    /// </summary>
    private static List<Run> Runs(List<Window> windows, Kind[] kinds)
    {
        var runs = new List<Run>();
        var i = 0;
        while (i < windows.Count)
        {
            if (kinds[i] != Kind.Shifted)
            {
                i++;
                continue;
            }
            var last = i;
            var other = 0;
            var shifts = new List<double> { windows[i].Shift };
            for (var k = i + 1; k < windows.Count; k++)
            {
                var agrees = kinds[k] == Kind.Shifted && Math.Abs(Wrap(windows[k].Shift - windows[i].Shift)) <= Agree;
                if (!agrees && kinds[k] == Kind.Shifted)
                    break;
                if (!agrees && ++other > MaxBridge)
                    break;
                if (!agrees)
                    continue;
                last = k;
                other = 0;
                shifts.Add(windows[k].Shift);
            }
            runs.Add(new Run(i, last, CircularMean(shifts)));
            i = last + 1;
        }
        return runs;
    }

    /// <summary>Folds each four-bar window into one beat, against the grid: where it folds strongest and how much stronger than on the grid.</summary>
    private static List<Window> Windows(double[] flux, double from, double to, double period, double grid)
    {
        var bins = (int)Math.Round(period);
        var fold = new double[bins];
        var smooth = new double[bins];
        var windows = new List<Window>();
        var half = WindowBeats * period / 2;
        for (var center = from + half; center + half <= to; center += StepBeats * period)
        {
            Array.Clear(fold);
            for (var f = (int)Math.Ceiling(center - half); f < (int)(center + half); f++)
                fold[(int)(Mod(f - grid, period) / period * bins) % bins] += flux[f];
            for (var b = 0; b < bins; b++) // ±2 frames, so a beat a frame early or late still counts
                smooth[b] = (fold[(b - 2 + bins) % bins] + 2 * fold[(b - 1 + bins) % bins] + 3 * fold[b] + 2 * fold[(b + 1) % bins] + fold[(b + 2) % bins]) / 9;
            var best = 0;
            for (var b = 1; b < bins; b++)
                if (smooth[b] > smooth[best])
                    best = b;
            windows.Add(new Window(center, Wrap((double)best / bins), smooth[best] / Math.Max(1e-9, smooth[0])));
        }
        return windows;
    }

    /// <summary>
    /// The beat of the <paramref name="next"/> grid, between <paramref name="lo"/> and <paramref name="hi"/>, that best
    /// splits the onset peaks: on <paramref name="previous"/>'s beats before it, on <paramref name="next"/>'s from it.
    /// <paramref name="floor"/>, when given, may itself be the answer, when the next grid explains everything from there.
    /// </summary>
    private static double Edge(double[] flux, double lo, double hi, double previous, double next, double period, double? floor)
    {
        var best = FirstBeatAtOrAfter(next, period, lo);
        var bestScore = double.NegativeInfinity;
        for (var b = best; b <= hi; b += period)
        {
            var score = PeakSum(flux, lo, b, previous, period) + PeakSum(flux, b, hi, next, period);
            if (score > bestScore)
                (best, bestScore) = (b, score);
        }
        return floor is { } f && best <= FirstBeatAtOrAfter(next, period, f) ? f : best;
    }

    /// <summary>Sums the onset function's peak (±<see cref="PeakReach"/> frames) at each beat of a grid in [from, to).</summary>
    private static double PeakSum(double[] flux, double from, double to, double grid, double period)
    {
        var sum = 0.0;
        for (var beat = FirstBeatAtOrAfter(grid, period, from); beat < to; beat += period)
        {
            var c = (int)Math.Round(beat);
            var peak = 0.0;
            for (var f = Math.Max(0, c - PeakReach); f <= Math.Min(flux.Length - 1, c + PeakReach); f++)
                peak = Math.Max(peak, flux[f]);
            sum += peak;
        }
        return sum;
    }

    private static double FirstBeatAtOrAfter(double grid, double period, double frame) =>
        grid + Math.Ceiling((frame - grid) / period - 1e-9) * period;

    /// <summary>The (fractional) frame at a time: the inverse of <see cref="OnsetEnvelope.FrameToMs"/>.</summary>
    private static double FrameOf(OnsetEnvelope odf, double ms) => (ms / 1000.0 * odf.SampleRate - odf.FrameSize / 2.0) / odf.HopSize;

    private static double CircularMean(IEnumerable<double> shifts)
    {
        double sin = 0, cos = 0;
        foreach (var s in shifts)
        {
            sin += Math.Sin(2 * Math.PI * s);
            cos += Math.Cos(2 * Math.PI * s);
        }
        return Math.Atan2(sin, cos) / (2 * Math.PI);
    }

    /// <summary>A fraction of a beat, wrapped into [−½, ½).</summary>
    private static double Wrap(double x) => x - Math.Floor(x + 0.5);

    private static double Mod(double x, double m) => ((x % m) + m) % m;
}
