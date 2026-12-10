using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// How long one kind of run may be, in notes: <see cref="Longest"/> is the most a run is left with as the model
/// wrote it; a longer one is cut into pieces of about <see cref="Burst"/> notes (each piece at most
/// <see cref="Longest"/>).
/// </summary>
public readonly record struct RunLimit(int Longest, int Burst)
{
    /// <summary>No limit: runs are left as they are.</summary>
    public static RunLimit None { get; } = new(int.MaxValue, int.MaxValue);
}

/// <summary>
/// The runs a difficulty allows: a run is notes in a row each at most 1/4 beat (<see cref="Quarter"/>) or
/// 1/2 beat (<see cref="Half"/>) after the one before.
/// </summary>
public readonly record struct StreamLimits(RunLimit Quarter, RunLimit Half)
{
    /// <summary>No limit: runs are left as they are.</summary>
    public static StreamLimits None { get; } = new(RunLimit.None, RunLimit.None);

    /// <summary>
    /// The limits for a target star rating, from 568 human taiko maps (150 sets), per half star:
    /// <list type="bullet">
    /// <item>the longest run is the median map's longest, which doubles about every 1.1★ for 1/4 runs (3 notes at
    /// 3.25★, 9 at 4.75★, 13 at 5.25★, 19 at 5.75★) and every 0.8★ for 1/2 runs (13 at 3.25★, 46 at 4.75★,
    /// 116 at 5.75★); most maps under 2.5★ have no 1/4 notes at all;</item>
    /// <item>the burst grows slower: for 1/4 runs it is the 75th percentile of every run of two or more notes,
    /// 3 notes up to 4★ and 5 from 4.5★ to 7★ (the 90th, 8 at 5.75★ and 9 at 6.25★, left generated 5–6.5★ maps
    /// with three times the human share of notes in 6–9-note streams); for 1/2 runs, the main rhythm of hard
    /// maps (half the notes of 5.5–6★ human maps are in 1/2 runs of 47 notes or more), it is the 90th percentile:
    /// 8 at 2.75★, 13 at 3.75★, 22 at 4.75★, 42 at 5.75★.</item>
    /// </list>
    /// Lengths are rounded to the nearest odd number, as human runs start and end on a beat or half beat.
    /// </summary>
    public static StreamLimits For(double targetStars)
    {
        if (!double.IsFinite(targetStars))
            throw new ArgumentOutOfRangeException(nameof(targetStars), "The target star rating must be a finite number.");
        return new StreamLimits(
            Limit(3.0 * Math.Pow(2.0, (targetStars - 3.0) / 1.08), 5.0 * Math.Pow(2.0, (targetStars - 5.5) / 4.0)),
            Limit(5.0 * Math.Pow(2.0, (targetStars - 2.25) / 0.8), 8.0 * Math.Pow(2.0, (targetStars - 2.75) / 1.4)));
    }

    private static RunLimit Limit(double longest, double burst)
    {
        var max = NearestOdd(longest);
        return new RunLimit(max, Math.Min(max, NearestOdd(burst)));
    }

    private static int NearestOdd(double length) =>
        length >= int.MaxValue / 2 ? int.MaxValue : Math.Max(1, 2 * (int)Math.Round((length - 1.0) / 2.0) + 1);
}

/// <summary>
/// Cuts runs longer than a difficulty allows (<see cref="StreamLimits"/>) into shorter ones, as a human mapper
/// would: the model follows a busy song with notes for bars on end, where human maps play bursts with rests in
/// between. A run longer than its limit is cut into bursts of about the limit's burst length — few cuts, as each
/// removes notes, but pieces past the burst length cost more the longer they are. A cut removes the notes between
/// two kept ones, just enough to open a gap longer than the run's spacing — in a 1/4 stream, one note. Cuts go
/// where the song is quietest, keeping finishers, and so the pieces start and end on a beat or half beat (on a
/// beat, for 1/2 runs), as 96–98% of human 1/4 runs of three or more notes do. 1/4 runs are cut first, then
/// 1/2 runs. Drum rolls and swells end a run and are never removed.
/// </summary>
public static class StreamBreaker
{
    private const double MisalignedPenalty = 1.0; // per kept neighbour of a cut off the run's alignment grid
    private const double FinisherPenalty = 1.0;   // removing a finisher costs as much as one more removed note
    private const double StrongerBonus = 0.05;    // per metric level: of two aligned cuts, prefer the downbeat
    private const double ExcessPenalty = 0.5;     // per note a piece runs past the burst length: one cut ≈ 3 notes

    /// <summary>
    /// Returns a copy of <paramref name="tokens"/> with no run longer than <paramref name="limits"/> allows, and runs
    /// that were longer cut into bursts.
    /// </summary>
    /// <param name="metricLevels">Per tick, its position in the bar (<see cref="NoteThinner.MetricLevel"/>).</param>
    /// <param name="onsetStrength">Per tick, how strong the song's onset is there (0–1).</param>
    public static TaikoToken[] Break(
        IReadOnlyList<TaikoToken> tokens,
        int ticksPerBeat,
        IReadOnlyList<int> metricLevels,
        IReadOnlyList<float> onsetStrength,
        StreamLimits limits)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(metricLevels);
        ArgumentNullException.ThrowIfNull(onsetStrength);
        if (metricLevels.Count != tokens.Count || onsetStrength.Count != tokens.Count)
            throw new ArgumentException("tokens, metric levels and onset strengths must be the same length.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerBeat);
        Validate(limits.Quarter);
        Validate(limits.Half);

        var result = tokens.ToArray();
        // A 1/4 run's pieces start and end on a half beat or stronger (level 3), a 1/2 run's on a beat (level 2).
        Cut(result, Math.Max(1, ticksPerBeat / 4), limits.Quarter, 3, metricLevels, onsetStrength);
        Cut(result, Math.Max(1, ticksPerBeat / 2), limits.Half, 2, metricLevels, onsetStrength);
        return result;
    }

    private static void Validate(RunLimit limit)
    {
        if (limit.Longest < 1 || limit.Burst < 1 || limit.Burst > limit.Longest)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "A run limit needs 1 ≤ burst ≤ longest.");
    }

    /// <summary>Cuts every run (hits each at most <paramref name="span"/> ticks apart) longer than the limit allows.</summary>
    private static void Cut(TaikoToken[] tokens, int span, RunLimit limit, int alignLevel, IReadOnlyList<int> levels, IReadOnlyList<float> onset)
    {
        if (limit.Longest == int.MaxValue)
            return;

        var run = new List<int>();
        for (var t = 0; t <= tokens.Length; t++)
        {
            var end = t == tokens.Length;
            if (!end && tokens[t] == TaikoToken.None)
                continue;
            if (!end && TaikoTokens.IsHit(tokens[t]) && (run.Count == 0 || t - run[^1] <= span))
            {
                run.Add(t);
                continue;
            }

            if (run.Count > limit.Longest)
                CutRun(tokens, run, span, limit, alignLevel, levels, onset);
            run.Clear();
            if (!end && TaikoTokens.IsHit(tokens[t]))
                run.Add(t);
        }
    }

    /// <summary>
    /// Picks the cheapest set of notes to remove from one run so every piece left has at most the limit's longest
    /// length and pieces are more than <paramref name="span"/> ticks apart (dynamic programming over where each
    /// piece starts), then removes them. The run's first note is always kept.
    /// </summary>
    private static void CutRun(TaikoToken[] tokens, List<int> run, int span, RunLimit limit, int alignLevel, IReadOnlyList<int> levels, IReadOnlyList<float> onset)
    {
        var m = run.Count;
        var removeCost = new double[m + 1]; // prefix sums of each note's removal cost
        for (var k = 0; k < m; k++)
        {
            var tick = run[k];
            var cost = 1.0 + Math.Clamp(onset[tick], 0f, 1f) + (tokens[tick] is TaikoToken.LargeDon or TaikoToken.LargeKat ? FinisherPenalty : 0.0);
            removeCost[k + 1] = removeCost[k] + cost;
        }
        double Edge(int k) => levels[run[k]] > alignLevel ? MisalignedPenalty : StrongerBonus * levels[run[k]];
        double Excess(int start, int end) => ExcessPenalty * Math.Max(0, end - start + 1 - limit.Burst);

        // best[i]: least cost with a piece starting at note i; from[i]: that piece's predecessor (start, end).
        var best = new double[m];
        Array.Fill(best, double.PositiveInfinity);
        var from = new (int Start, int End)[m];
        best[0] = 0.0;
        var final = (Start: -1, End: -1);
        var finalCost = double.PositiveInfinity;

        for (var i = 0; i < m; i++)
        {
            if (double.IsPositiveInfinity(best[i]))
                continue;
            for (var j = i; j < m && j - i < limit.Longest; j++)
            {
                var piece = best[i] + Excess(i, j);

                // End the run here, removing whatever is left after this piece.
                var tail = piece + removeCost[m] - removeCost[j + 1] + (j < m - 1 ? Edge(j) : 0.0);
                if (tail < finalCost)
                {
                    finalCost = tail;
                    final = (i, j);
                }

                // Or start the next piece at note next, removing the notes in between.
                for (var next = j + 2; next < m && run[next] - run[j] <= 2 * span; next++)
                {
                    if (run[next] - run[j] <= span)
                        continue;
                    var cost = piece + removeCost[next] - removeCost[j + 1] + Edge(j) + Edge(next);
                    if (cost < best[next])
                    {
                        best[next] = cost;
                        from[next] = (i, j);
                    }
                }
            }
        }

        if (final.Start < 0)
            return; // no way to cut it (cannot happen with a limit of one or more): leave the run as it is

        var keep = new bool[m];
        for (var piece = final; ; piece = from[piece.Start])
        {
            for (var k = piece.Start; k <= piece.End; k++)
                keep[k] = true;
            if (piece.Start == 0)
                break;
        }
        for (var k = 0; k < m; k++)
            if (!keep[k])
                tokens[run[k]] = TaikoToken.None;
    }
}
