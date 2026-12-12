using TaikoMapper.Audio.Onsets;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Audio.Timing;

/// <summary>
/// Follows tempo ramps — a song speeding up or slowing down over many beats, as speedcore intros and breakdowns
/// often do — beat by beat, where the tempo regions (<see cref="TimingAnalyzer.AnalyzeMultiTempo"/>) can only hold one
/// tempo each. A ramp never gives three windows that agree on a tempo, so the regions put it under one tempo: in
/// Kobaryo's "Tool-Assisted Speedcore (TQBF Frame Advance RMX)", whose first 28 s go from 100 to 196 BPM, the first 24 s
/// got 211 BPM.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item><b>Which regions.</b> A region is <i>steady</i> when most of its tempo windows (folded by octaves) are within
/// 3% of its tempo. A region that isn't, and whose windows trend one way (rank correlation with time, each folded toward
/// the window before), may be a ramp. Single-tempo songs are never touched.</item>
/// <item><b>Tracking.</b> From a downbeat of a steady neighbour's grid, a few seconds inside it, a dynamic programme
/// follows the beats into the ramp: each beat may be up to 3.5% longer or shorter than the one before, at a cost; it
/// scores the onset function where the beats land, and how much the music around each beat repeats at that beat's
/// length (the onset function's autocorrelation), so a path can't drift through lengths the music doesn't have. It may
/// run at the neighbour's beat, half of it or double it (dense music often repeats at double the beat), and is brought
/// back to the neighbour's beat after.</item>
/// <item><b>Timing points.</b> The tracked beats, lightly smoothed, give a timing point per bar (aligned with the
/// neighbour's downbeats) at the bar's mean beat length, or per beat where that misses a beat by more than 5 ms. The
/// ramp starts and ends where the tracked beats leave the steady grids, on their downbeats, so those keep their phase.</item>
/// <item><b>Kept only if better.</b> The ramp's beats must sit clearly higher on the onset function than the
/// region's flat grid did, change the tempo by at least 6% end to end, and never jump by more than 8% from one timing
/// point to the next.</item>
/// </list>
/// </remarks>
internal static class TempoRamps
{
    private const double NearFraction = 0.03;   // a window is at the region's tempo within 3% (or an octave of it)
    private const double SteadyShare = 0.6;     // a steady region has at least this share of its windows at its tempo
    private const double MinTrend = 0.6;        // a ramp's windows rank-correlate with time at least this much
    private const double AnchorLeadMs = 6000;   // how far into the steady neighbour tracking starts
    private const double JoinToleranceMs = 12;  // a tracked beat this close to a steady grid's is still on it
    private const double MaxStep = 0.035;       // the most a beat may differ in length from the one before
    private const double StepCost = 0.5;        // cost of a change in beat length, per (change / 1%)²
    private const double BeatCost = 0.5;        // what each beat costs, so a path doesn't add beats for weak onsets
    private const double PeriodicWeight = 4.0;  // reward per beat for a beat length the music around it repeats at
    private const double PeriodicReachSeconds = 2.0;
    private const double PeriodicHopSeconds = 0.25;
    private const double NormalizeSeconds = 2.0; // the onset function is taken against its own ±2 s
    private const double MinGain = 0.15;        // the ramp's beats sit this much higher (in z) than the flat grid's
    private const double MinChange = 0.06;      // a ramp changes the tempo by at least 6% end to end
    private const double MaxJump = 0.08;        // and never by more than 8% from one timing point to the next
    private const double MinSpanMs = 4000;
    private const double BarToleranceMs = 5;    // a bar at its mean beat length may miss a tracked beat by this much

    /// <param name="regions">The tempo regions, in order: frames [Start, End) and their tempo.</param>
    /// <param name="segments">The timing points made for them: one per region, in the same order.</param>
    /// <param name="windows">The tempo windows the regions came from: their frames [Start, End) and their own tempo.</param>
    /// <returns>The timing points with any ramps followed; <paramref name="segments"/> itself when there are none.</returns>
    public static IReadOnlyList<TimingSegment> Follow(
        OnsetEnvelope odf, IReadOnlyList<(int Start, int End, double Bpm)> regions, IReadOnlyList<TimingSegment> segments,
        IReadOnlyList<(int Start, int End, double Bpm)> windows, TimingTrace? trace)
    {
        if (regions.Count < 2 || segments.Count != regions.Count)
            return segments;

        var steady = new bool[regions.Count];
        var rampLike = new bool[regions.Count];
        for (var r = 0; r < regions.Count; r++)
        {
            var inside = windows.Where(w => w.Start >= regions[r].Start && w.End <= regions[r].End).Select(w => w.Bpm).ToList();
            steady[r] = inside.Count >= 3 && NearShare(inside, segments[r].Bpm) >= SteadyShare;
            rampLike[r] = inside.Count < 3 || Math.Abs(Trend(inside)) >= MinTrend;
        }
        if (!steady.Any(s => s) || Enumerable.Range(0, regions.Count).All(r => steady[r] || !rampLike[r]))
            return segments;

        var z = Normalize(odf);
        var candidates = new List<Ramp>();
        for (var r = 0; r < regions.Count; r++)
        {
            if (steady[r] || !rampLike[r])
                continue;
            foreach (var n in (ReadOnlySpan<int>)[r + 1, r - 1])
            {
                if (n < 0 || n >= regions.Count || !steady[n])
                    continue;
                var other = n > r ? r - 1 : r + 1;
                var ramp = Candidate(odf, z, regions, segments, r, n, other >= 0 && other < regions.Count && steady[other] ? other : -1);
                if (ramp is null)
                    continue;
                trace?.Ramps.Add(new RampTrace(ramp.FromMs, ramp.ToMs, ramp.Points[0].Bpm, ramp.Points[^1].Bpm, ramp.Gain, ramp.Change, ramp.Accepted));
                if (ramp.Accepted)
                    candidates.Add(ramp);
            }
        }
        if (candidates.Count == 0)
            return segments;

        // Best first; a region followed as a ramp can't anchor another, nor can an anchor be replaced.
        var replaced = new HashSet<int>();
        var anchors = new HashSet<int>();
        var result = segments.ToList();
        foreach (var ramp in candidates.OrderByDescending(c => c.Gain))
        {
            if (replaced.Contains(ramp.Region) || anchors.Contains(ramp.Region) || replaced.Contains(ramp.Anchor)
                || (ramp.Joined >= 0 && replaced.Contains(ramp.Joined)))
                continue;
            replaced.Add(ramp.Region);
            anchors.Add(ramp.Anchor);
            if (ramp.Joined >= 0)
                anchors.Add(ramp.Joined);
            result = Apply(result, segments[ramp.Region], ramp);
        }
        return result;
    }

    /// <summary>A ramp found in a region, from <see cref="FromMs"/> to <see cref="ToMs"/>, and its timing points.</summary>
    private sealed record Ramp(
        int Region, int Anchor, int Joined, double FromMs, double ToMs, List<TimingSegment> Points,
        TimingSegment? After, double Gain, double Change, bool Accepted);

    /// <summary>The share of <paramref name="bpms"/> within <see cref="NearFraction"/> of <paramref name="bpm"/> or an octave of it.</summary>
    private static double NearShare(List<double> bpms, double bpm) =>
        bpms.Count == 0 ? 0 : (double)bpms.Count(w =>
            Math.Abs(Math.Log(w / bpm)) <= NearFraction
            || Math.Abs(Math.Log(w / (bpm * 2))) <= NearFraction
            || Math.Abs(Math.Log(w / (bpm / 2))) <= NearFraction) / bpms.Count;

    /// <summary>
    /// Spearman's rank correlation of the windows' tempo with time, each folded by octaves toward the window before, so a
    /// ramp that doubles its tempo still reads as one rise.
    /// </summary>
    private static double Trend(List<double> bpms)
    {
        var folded = new double[bpms.Count];
        for (var i = 0; i < bpms.Count; i++)
        {
            var bpm = bpms[i];
            if (i > 0)
            {
                while (bpm < folded[i - 1] / Math.Sqrt(2))
                    bpm *= 2;
                while (bpm > folded[i - 1] * Math.Sqrt(2))
                    bpm /= 2;
            }
            folded[i] = bpm;
        }
        var n = folded.Length;
        var ranks = folded.Select(x => folded.Count(y => y < x) + 0.5 * (folded.Count(y => y == x) - 1)).ToArray();
        double mi = (n - 1) / 2.0, mr = ranks.Average(), num = 0, di = 0, dr = 0;
        for (var i = 0; i < n; i++)
        {
            num += (i - mi) * (ranks[i] - mr);
            di += (i - mi) * (i - mi);
            dr += (ranks[i] - mr) * (ranks[i] - mr);
        }
        return di > 0 && dr > 0 ? num / Math.Sqrt(di * dr) : 0;
    }

    /// <summary>
    /// Tracks region <paramref name="r"/> from steady neighbour <paramref name="n"/>, through to steady
    /// <paramref name="other"/> on its far side if there is one (-1: to the region's far edge), and judges it.
    /// </summary>
    private static Ramp? Candidate(
        OnsetEnvelope odf, double[] z, IReadOnlyList<(int Start, int End, double Bpm)> regions, IReadOnlyList<TimingSegment> segments,
        int r, int n, int other)
    {
        var grid = segments[n];
        var beatMs = grid.BeatLengthMs;
        var meter = Math.Max(1, grid.BeatsPerMeasure);
        var backward = n > r;
        double StartMs(int k) => k == 0 ? double.NegativeInfinity : odf.FrameToMs(regions[k].Start);
        double EndMs(int k) => k == regions.Count - 1 ? double.PositiveInfinity : odf.FrameToMs(regions[k].End);
        var songStart = odf.FrameToMs(0);
        var songEnd = odf.FrameToMs(odf.Count - 1);

        // A downbeat of the neighbour's grid, a few seconds into it.
        var boundary = backward ? odf.FrameToMs(regions[n].Start) : odf.FrameToMs(regions[n].End);
        var target = backward
            ? Math.Min(Math.Min(EndMs(n), songEnd), boundary + AnchorLeadMs)
            : Math.Max(Math.Max(StartMs(n), songStart), boundary - AnchorLeadMs);
        var bar = beatMs * meter;
        var anchor = grid.StartMs + Math.Round((target - grid.StartMs) / bar) * bar;
        if (backward ? anchor > Math.Min(EndMs(n), songEnd) : anchor < Math.Max(StartMs(n), songStart))
            anchor -= (backward ? 1 : -1) * bar;

        // Up to the region's far edge, or a few seconds into a steady region past it, to join that one's grid.
        double far = backward
            ? (other >= 0 ? Math.Max(StartMs(other), odf.FrameToMs(regions[r].Start) - AnchorLeadMs) : Math.Max(songStart, StartMs(r)))
            : (other >= 0 ? Math.Min(EndMs(other), odf.FrameToMs(regions[r].End) + AnchorLeadMs) : Math.Min(songEnd, EndMs(r)));
        var path = Track(odf, z, anchor, beatMs, far);
        if (path.Length < 2 * meter)
            return null;

        // path[i] is i beats from the anchor (a downbeat): the ramp starts at the last downbeat whose bar is still all
        // on the anchor's grid…
        var start = 0;
        for (var i = meter; i < path.Length; i += meter)
        {
            var allOn = true;
            for (var j = i - meter + 1; j <= i && allOn; j++)
                allOn = OnGrid(grid, path[j]);
            if (!allOn)
                break;
            start = i;
        }
        // …and ends on the first downbeat from which the rest is on the far steady region's grid, or else at the
        // region's own edge.
        var end = path.Length - 1;
        var joined = -1;
        if (other >= 0)
        {
            var f = segments[other];
            var farBar = f.BeatLengthMs * Math.Max(1, f.BeatsPerMeasure);
            for (var i = path.Length - 1; i > start && OnGrid(f, path[i]); i--)
                if (OnGrid(f, path[i], farBar))
                {
                    end = i;
                    joined = other;
                }
        }
        if (joined < 0)
        {
            var edgeMs = backward ? odf.FrameToMs(regions[r].Start) : odf.FrameToMs(regions[r].End);
            while (end > start && (backward ? path[end] < edgeMs : path[end] > edgeMs))
                end--;
        }
        if (end - start < 2 * meter)
            return null;

        // In time order; the downbeats are the anchor's end's, every meter beats.
        var chosen = path[start..(end + 1)];
        double[] ordered;
        int firstDownbeat;
        if (backward)
        {
            ordered = [.. chosen.Reverse()];
            firstDownbeat = (ordered.Length - 1) % meter;
        }
        else
        {
            ordered = chosen;
            firstDownbeat = 0;
        }
        var points = ToSegments(ordered, meter, firstDownbeat);
        var fromMs = ordered[0];
        var toMs = ordered[^1];

        // Where the ramp meets a steady grid it starts or ends exactly on that grid's beat, and that grid resumes after it.
        TimingSegment? after = null;
        var farGrid = joined >= 0 ? segments[joined] : (TimingSegment?)null;
        if (backward)
        {
            toMs = Snap(grid, toMs);
            after = new TimingSegment(toMs, grid.Bpm, grid.BeatsPerMeasure);
            if (farGrid is { } g)
                fromMs = Snap(g, fromMs);
        }
        else
        {
            fromMs = Snap(grid, fromMs);
            if (farGrid is { } g)
            {
                toMs = Snap(g, toMs);
                after = new TimingSegment(toMs, g.Bpm, g.BeatsPerMeasure);
            }
        }
        points[0] = new TimingSegment(fromMs, points[0].Bpm, points[0].BeatsPerMeasure);

        var flat = BeatsOf(segments, fromMs, toMs);
        var rampBeats = BeatsOf(points, fromMs, toMs);
        var gain = Fit(odf, z, rampBeats) - Fit(odf, z, flat);
        var head = points.Take(3).Average(p => p.Bpm);
        var tail = points.TakeLast(3).Average(p => p.Bpm);
        var change = Math.Abs(Math.Log(head / tail));
        var jump = points.Count < 2 ? 0 : points.Zip(points.Skip(1)).Max(p => Math.Abs(Math.Log(p.Second.Bpm / p.First.Bpm)));
        var accepted = gain >= MinGain && change >= MinChange && jump <= MaxJump && toMs - fromMs >= MinSpanMs;
        return new Ramp(r, n, joined, fromMs, toMs, points, after, gain, change, accepted);
    }

    /// <summary>
    /// <paramref name="segments"/> with the ramp's timing points from its start to its end, and the steady grid it meets
    /// resumed after it. The region's own timing point goes; a ramp tracked back to the song's start replaces all before it.
    /// </summary>
    private static List<TimingSegment> Apply(List<TimingSegment> segments, TimingSegment replaced, Ramp ramp)
    {
        var first = ramp.Region == 0;
        var kept = segments.Where(s =>
            s != replaced
            && !(s.StartMs >= ramp.FromMs - 1 && s.StartMs <= ramp.ToMs + 1)
            && !(first && s.StartMs < ramp.FromMs)).ToList();
        kept.AddRange(ramp.Points);
        if (ramp.After is { } after)
        {
            kept.RemoveAll(s => Math.Abs(s.StartMs - after.StartMs) < 1);
            kept.Add(after);
        }
        else if (ramp.Points.Count > 0)
        {
            // The ramp runs to the region's edge: its last beat length carries on to the next timing point.
            var last = ramp.Points[^1];
            kept.Add(new TimingSegment(ramp.ToMs, last.Bpm, last.BeatsPerMeasure));
        }
        return [.. kept.OrderBy(s => s.StartMs)];
    }

    private static double Snap(TimingSegment grid, double ms) =>
        grid.StartMs + Math.Round((ms - grid.StartMs) / grid.BeatLengthMs) * grid.BeatLengthMs;

    /// <summary>Whether <paramref name="ms"/> is within <see cref="JoinToleranceMs"/> of a multiple of <paramref name="periodMs"/> (default: a beat) of the grid.</summary>
    private static bool OnGrid(TimingSegment grid, double ms, double? periodMs = null)
    {
        var period = periodMs ?? grid.BeatLengthMs;
        var r = ((ms - grid.StartMs) % period + period) % period;
        return Math.Min(r, period - r) <= JoinToleranceMs;
    }

    /// <summary>Each timing point's beats, up to the next timing point, within [<paramref name="fromMs"/>, <paramref name="toMs"/>].</summary>
    private static double[] BeatsOf(IReadOnlyList<TimingSegment> segments, double fromMs, double toMs)
    {
        var beats = new List<double>();
        for (var i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            var stop = i + 1 < segments.Count ? segments[i + 1].StartMs : double.PositiveInfinity;
            var a = i == 0 ? fromMs : Math.Max(fromMs, s.StartMs);
            var b = Math.Min(toMs, stop - 1);
            for (var k = Math.Ceiling((a - s.StartMs) / s.BeatLengthMs - 1e-9); s.StartMs + k * s.BeatLengthMs <= b; k++)
                beats.Add(s.StartMs + k * s.BeatLengthMs);
        }
        return [.. beats];
    }

    /// <summary>The mean of the normalised onset function at <paramref name="beats"/> (the best of ±1 frame).</summary>
    private static double Fit(OnsetEnvelope odf, double[] z, double[] beats)
    {
        if (beats.Length == 0)
            return 0;
        var sum = 0.0;
        foreach (var beat in beats)
        {
            var f = (int)Math.Round(FrameOf(odf, beat));
            var best = double.NegativeInfinity;
            for (var d = -1; d <= 1; d++)
                if (f + d >= 0 && f + d < z.Length)
                    best = Math.Max(best, z[f + d]);
            sum += double.IsFinite(best) ? best : 0;
        }
        return sum / beats.Length;
    }

    private static double FrameOf(OnsetEnvelope odf, double ms) => (ms - odf.FrameToMs(0)) * odf.FrameRate / 1000.0;

    /// <summary>The onset function against its own ±<see cref="NormalizeSeconds"/>: (x − mean) / standard deviation.</summary>
    internal static double[] Normalize(OnsetEnvelope odf)
    {
        var x = odf.Flux;
        var reach = (int)(NormalizeSeconds * odf.FrameRate);
        var sum = new double[x.Length + 1];
        var squares = new double[x.Length + 1];
        for (var i = 0; i < x.Length; i++)
        {
            sum[i + 1] = sum[i] + x[i];
            squares[i + 1] = squares[i] + x[i] * x[i];
        }
        var z = new double[x.Length];
        for (var i = 0; i < x.Length; i++)
        {
            int a = Math.Max(0, i - reach), b = Math.Min(x.Length, i + reach + 1);
            var count = b - a;
            var mean = (sum[b] - sum[a]) / count;
            var variance = Math.Max(0, (squares[b] - squares[a]) / count - mean * mean);
            z[i] = variance <= 1e-18 ? 0 : (x[i] - mean) / Math.Sqrt(variance);
        }
        return z;
    }

    /// <summary>
    /// The beats from <paramref name="anchorMs"/> (a beat, whose length is <paramref name="beatMs"/>) toward
    /// <paramref name="farMs"/>, in that order, at the anchor's beat length's level; empty when there is no room.
    /// </summary>
    internal static double[] Track(OnsetEnvelope odf, double[] z, double anchorMs, double beatMs, double farMs)
    {
        var dir = farMs < anchorMs ? -1 : 1;
        var anchor = FrameOf(odf, anchorMs);
        var span = (int)Math.Floor(Math.Min(Math.Abs(FrameOf(odf, farMs) - anchor), dir < 0 ? anchor : z.Length - 2 - anchor));
        var p0 = beatMs * odf.FrameRate / 1000.0;
        if (span < 2 * p0 || p0 < 4)
            return [];
        var minI = Math.Max(6, (int)Math.Floor(p0 * 0.25));
        var maxI = (int)Math.Ceiling(p0 * 3.0);
        var nI = maxI - minI + 1;

        double Weight(int d)
        {
            var f = anchor + dir * d;
            var f0 = (int)Math.Floor(f);
            if (f0 < 0 || f0 + 1 >= z.Length)
                return 0;
            var frac = f - f0;
            return z[f0] * (1 - frac) + z[f0 + 1] * frac;
        }

        // How much the music repeats at each beat length around each point of the path (every hop, interpolated between).
        var hop = Math.Max(1, (int)(PeriodicHopSeconds * odf.FrameRate));
        var reach = (int)(PeriodicReachSeconds * odf.FrameRate);
        var columns = span / hop + 2;
        var periodicity = new float[columns * nI];
        for (var j = 0; j < columns; j++)
        {
            var center = (int)Math.Round(anchor + dir * j * hop);
            int a = Math.Max(0, center - reach), b = Math.Min(z.Length, center + reach);
            var norm = 0.0;
            for (var t = a; t < b; t++)
                norm += z[t] * z[t];
            if (norm <= 0)
                continue;
            for (var k = 0; k < nI; k++)
            {
                var lag = minI + k;
                var sum = 0.0;
                for (var t = a; t + lag < b; t++)
                    sum += z[t] * z[t + lag];
                periodicity[j * nI + k] = (float)(sum / norm);
            }
        }
        float Periodic(int d, int k)
        {
            var x = (double)d / hop;
            var j = Math.Min(columns - 2, (int)x);
            var frac = (float)(x - j);
            return periodicity[j * nI + k] * (1 - frac) + periodicity[(j + 1) * nI + k] * frac;
        }

        // Scores for the last maxI + 1 frames only (a beat reaches back at most maxI); the steps taken, for all.
        var rows = maxI + 1;
        var score = new float[rows * nI];
        var from = new sbyte[(span + 1) * nI];
        Array.Fill(score, float.NegativeInfinity);
        // The path may start at the anchor's beat, at half of it or double it: brought back to the beat below.
        foreach (var level in (ReadOnlySpan<double>)[1.0, 0.5, 2.0])
        {
            var k0 = (int)Math.Round(p0 * level) - minI;
            if (k0 >= 0 && k0 < nI)
                score[k0] = 0;
        }
        for (var d = 1; d <= span; d++)
        {
            var weight = (float)(Weight(d) - BeatCost);
            var row = d % rows * nI;
            for (var k = 0; k < nI; k++)
            {
                score[row + k] = float.NegativeInfinity;
                var interval = minI + k;
                var previous = d - interval;
                if (previous < 0)
                    continue;
                var previousRow = previous % rows * nI;
                var maxStep = Math.Max(1, (int)Math.Round(interval * MaxStep));
                var best = float.NegativeInfinity;
                sbyte step = 0;
                for (var s = -maxStep; s <= maxStep; s++)
                {
                    var kk = k + s;
                    if (kk < 0 || kk >= nI)
                        continue;
                    var v = score[previousRow + kk];
                    if (float.IsNegativeInfinity(v))
                        continue;
                    var change = (double)s / interval / 0.01;
                    v -= (float)(StepCost * change * change);
                    if (v > best)
                    {
                        best = v;
                        step = (sbyte)s;
                    }
                }
                if (float.IsNegativeInfinity(best))
                    continue;
                score[row + k] = best + weight + (float)PeriodicWeight * Periodic(d, k);
                from[d * nI + k] = step;
            }
        }

        // The last beat: the best path whose next beat would fall past the far end.
        var bestScore = float.NegativeInfinity;
        int bd = -1, bk = -1;
        for (var d = Math.Max(1, span - maxI); d <= span; d++)
            for (var k = 0; k < nI; k++)
            {
                var v = score[d % rows * nI + k];
                if (d + minI + k > span && v > bestScore)
                {
                    bestScore = v;
                    bd = d;
                    bk = k;
                }
            }
        if (bd < 0)
            return [];

        var beats = new List<double>();
        while (bd > 0)
        {
            beats.Add(odf.FrameToMs(anchor + dir * bd));
            var interval = minI + bk;
            var s = from[bd * nI + bk];
            bd -= interval;
            bk += s;
        }
        beats.Add(anchorMs);
        beats.Reverse();
        if (beats.Count < 3)
            return [.. beats];

        // Back to the anchor's level: every other beat when the path ran at double it, midpoints when at half.
        var ratio = Math.Abs(beats[1] - beats[0]) / beatMs;
        if (ratio < 0.7)
            return [.. beats.Where((_, i) => i % 2 == 0)];
        if (ratio > 1.5)
        {
            var filled = new List<double>(beats.Count * 2);
            for (var i = 0; i + 1 < beats.Count; i++)
            {
                filled.Add(beats[i]);
                filled.Add((beats[i] + beats[i + 1]) / 2);
            }
            filled.Add(beats[^1]);
            return [.. filled];
        }
        return [.. beats];
    }

    /// <summary>
    /// Beats (in time order) → timing points: one per bar of <paramref name="meter"/> beats at the bar's mean beat length,
    /// bars starting at <paramref name="firstDownbeat"/> (a partial bar before it), or one per beat where the bar's
    /// length misses a beat by more than <see cref="BarToleranceMs"/>.
    /// </summary>
    private static List<TimingSegment> ToSegments(double[] beats, int meter, int firstDownbeat)
    {
        // Light smoothing: each inner beat moves toward its neighbours' mean, twice; the ends stay.
        var smooth = (double[])beats.Clone();
        for (var pass = 0; pass < 2; pass++)
        {
            var next = (double[])smooth.Clone();
            for (var i = 1; i < smooth.Length - 1; i++)
                next[i] = 0.5 * smooth[i] + 0.25 * (smooth[i - 1] + smooth[i + 1]);
            smooth = next;
        }

        var points = new List<TimingSegment>();
        var i0 = 0;
        while (i0 < smooth.Length - 1)
        {
            var toDownbeat = ((firstDownbeat - i0) % meter + meter) % meter;
            var i1 = Math.Min(smooth.Length - 1, i0 + (toDownbeat == 0 ? meter : toDownbeat));
            var beat = (smooth[i1] - smooth[i0]) / (i1 - i0);
            var worst = 0.0;
            for (var j = i0; j <= i1; j++)
                worst = Math.Max(worst, Math.Abs(smooth[i0] + (j - i0) * beat - smooth[j]));
            if (worst > BarToleranceMs && i1 - i0 > 1)
            {
                i1 = i0 + 1;
                beat = smooth[i1] - smooth[i0];
            }
            points.Add(new TimingSegment(smooth[i0], 60_000.0 / beat, meter));
            i0 = i1;
        }
        return points;
    }
}
