using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// How long a 1/2 run may be, in notes: <see cref="Longest"/> is the most a run is left with as the model wrote it;
/// a longer one is cut into pieces of about <see cref="Burst"/> notes (each piece at most <see cref="Longest"/>).
/// </summary>
public readonly record struct RunLimit(int Longest, int Burst)
{
    /// <summary>No limit: runs are left as they are.</summary>
    public static RunLimit None { get; } = new(int.MaxValue, int.MaxValue);
}

/// <summary>
/// The runs a difficulty allows: a run is notes in a row each at most 1/4 beat (<see cref="Quarter"/>, the most
/// notes such a run is left with) or 1/2 beat (<see cref="Half"/>) after the one before.
/// </summary>
public readonly record struct StreamLimits(int Quarter, RunLimit Half)
{
    /// <summary>No limit: runs are left as they are.</summary>
    public static StreamLimits None { get; } = new(int.MaxValue, RunLimit.None);

    /// <summary>
    /// The limits for a target star rating, from 568 human taiko maps (150 sets), per half star:
    /// <list type="bullet">
    /// <item>the longest run is the median map's longest, which doubles about every 1.1★ for 1/4 runs (3 notes at
    /// 3.25★, 9 at 4.75★, 13 at 5.25★, 19 at 5.75★) and every 0.8★ for 1/2 runs (13 at 3.25★, 46 at 4.75★,
    /// 116 at 5.75★); most maps under 2.5★ have no 1/4 notes at all;</item>
    /// <item>a longer 1/2 run — the main rhythm of hard maps (half the notes of 5.5–6★ human maps are in 1/2 runs of
    /// 47 notes or more) — is cut into pieces of about the 90th percentile: 8 at 2.75★, 13 at 3.75★, 22 at 4.75★,
    /// 42 at 5.75★. A longer 1/4 run is cut into bursts of human lengths, which hardly change with the rating
    /// (<see cref="StreamBreaker"/>).</item>
    /// </list>
    /// Lengths are rounded to the nearest odd number, as human runs start and end on a beat or half beat.
    /// </summary>
    public static StreamLimits For(double targetStars)
    {
        if (!double.IsFinite(targetStars))
            throw new ArgumentOutOfRangeException(nameof(targetStars), "The target star rating must be a finite number.");
        var halfLongest = NearestOdd(5.0 * Math.Pow(2.0, (targetStars - 2.25) / 0.8));
        return new StreamLimits(
            NearestOdd(3.0 * Math.Pow(2.0, (targetStars - 3.0) / 1.08)),
            new RunLimit(halfLongest, Math.Min(halfLongest, NearestOdd(8.0 * Math.Pow(2.0, (targetStars - 2.75) / 1.4)))));
    }

    private static int NearestOdd(double length) =>
        length >= int.MaxValue / 2 ? int.MaxValue : Math.Max(1, 2 * (int)Math.Round((length - 1.0) / 2.0) + 1);
}

/// <summary>
/// Cuts runs longer than a difficulty allows (<see cref="StreamLimits"/>) into shorter ones, as a human mapper
/// would: the model follows a busy song with notes for bars on end, where human maps play bursts with rests in
/// between. A cut removes the notes between two kept ones, just enough to open a gap longer than the run's
/// spacing — in a 1/4 stream, one note. Where cuts go follows the model itself: as it decodes, it says at every
/// tick how likely a rest was there, given the song and the notes so far, and that knows far better than the
/// song's onsets where a human rests (on 120 human sets, a 1/4 off-beat left empty in a stream had the higher
/// probability in 72% of pairs with a played one — 59% for the onset strength). Finishers are kept.
/// <list type="bullet">
/// <item>A long 1/4 run is cut into bursts whose lengths are drawn from the human mix (<see cref="BurstMix"/>) —
/// mostly 3 and 5 notes, some 7 and longer ones, single notes and pairs — and seldom the same length twice in a
/// row, with the cuts drawn where the model most expected a rest: the cuts are sampled from those together (forward
/// filtering, backward sampling), seeded, so the bursts vary like the song does rather than repeating one length.
/// On 32 songs, cut streams of 6★ maps had 83% of their bursts 5 notes long and 76% the length of the one before
/// with a single best cut; sampled, 3 notes 47%, 5 22%, 7 13%, 25% the length of the one before (human maps: 46%,
/// 21%, 7%, 33%).</item>
/// <item>A long 1/2 run, a whole section of the map, is cut into phrases of about its burst length, with as few
/// cuts as that allows, each where the model most expected a rest and so the phrases start on a beat.</item>
/// </list>
/// 1/4 runs are cut first, then 1/2 runs. Drum rolls and swells end a run and are never removed.
/// </summary>
public static class StreamBreaker
{
    private const double RestWeight = 1.0;         // how strongly a 1/4 cut is drawn to where the model expected a rest
    private const double FinisherLogWeight = -8.0; // a 1/4 cut all but never takes a finisher (e^-8 ≈ 0.03% as often)
    private const double RepeatWeight = 0.5;       // a 1/4 burst as long as the one before is half as likely
    private const int LengthClasses = 12;          // burst lengths told apart for RepeatWeight (12 = 12 notes or more)
    private const double MisalignedPenalty = 1.0;  // 1/2 runs: per kept neighbour of a cut off the beat
    private const double FinisherPenalty = 1.0;    // 1/2 runs: removing a finisher costs as much as one more removed note
    private const double StrongerBonus = 0.05;     // 1/2 runs: per metric level: of two aligned cuts, prefer the downbeat
    private const double ExcessPenalty = 0.5;      // 1/2 runs: per note a piece runs past the burst length

    /// <summary>
    /// How often human 1/4 bursts have each length (index 1–11; longer ones share <see cref="LongBurstWeight"/>), per
    /// 100 runs of two or more notes: the runs of busy stretches (notes at most 1/2 beat apart, 16 or more) in the
    /// one-tempo taiko maps of 1,009 corpus songs, 92,745 runs — 3 notes 46%, 5 21%, 2 14%, 7 7%, 9 3%, about the
    /// same from 3★ to 8★ — plus single notes (10), which make a 1/2 rhythm of the stream.
    /// </summary>
    private static readonly double[] BurstMix = [0, 10.0, 13.8, 45.8, 3.4, 20.9, 1.0, 7.0, 0.4, 2.6, 0.2, 1.1];
    private const double LongBurstWeight = 3.8; // 12 notes or more, falling off by LongBurstDecay per note
    private const double LongBurstDecay = 0.9;
    private static readonly double BurstTotal = BurstMix.Sum() + LongBurstWeight;

    /// <summary>
    /// Returns a copy of <paramref name="tokens"/> with no run longer than <paramref name="limits"/> allows, and runs
    /// that were longer cut into bursts.
    /// </summary>
    /// <param name="metricLevels">Per tick, its position in the bar (<see cref="NoteThinner.MetricLevel"/>).</param>
    /// <param name="restProbability">Per tick, how likely the model thought a rest was there as it decoded.</param>
    /// <param name="seed">Seeds the 1/4 cuts: the same seed gives the same cuts.</param>
    public static TaikoToken[] Break(
        IReadOnlyList<TaikoToken> tokens,
        int ticksPerBeat,
        IReadOnlyList<int> metricLevels,
        IReadOnlyList<float> restProbability,
        StreamLimits limits,
        int seed)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(metricLevels);
        ArgumentNullException.ThrowIfNull(restProbability);
        if (metricLevels.Count != tokens.Count || restProbability.Count != tokens.Count)
            throw new ArgumentException("tokens, metric levels and rest probabilities must be the same length.");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerBeat);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limits.Quarter);
        if (limits.Half.Longest < 1 || limits.Half.Burst < 1 || limits.Half.Burst > limits.Half.Longest)
            throw new ArgumentOutOfRangeException(nameof(limits), limits, "A run limit needs 1 ≤ burst ≤ longest.");

        var result = tokens.ToArray();
        var quarter = Math.Max(1, ticksPerBeat / 4);
        var half = Math.Max(1, ticksPerBeat / 2);
        if (limits.Quarter != int.MaxValue)
            foreach (var run in Runs(result, quarter, limits.Quarter))
                Remove(result, run, SampleBursts(result, run, quarter, limits.Quarter, metricLevels, restProbability, new Random(unchecked(seed * 486187739 + run[0]))));
        // A 1/2 run's phrases start and end on a beat (level 2).
        if (limits.Half.Longest != int.MaxValue)
            foreach (var run in Runs(result, half, limits.Half.Longest))
                Remove(result, run, CutPhrases(result, run, half, limits.Half, 2, metricLevels, restProbability));
        return result;
    }

    /// <summary>Every run (hits each at most <paramref name="span"/> ticks apart) longer than <paramref name="longest"/>.</summary>
    private static List<List<int>> Runs(TaikoToken[] tokens, int span, int longest)
    {
        var runs = new List<List<int>>();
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

            if (run.Count > longest)
                runs.Add(run);
            run = [];
            if (!end && TaikoTokens.IsHit(tokens[t]))
                run.Add(t);
        }
        return runs;
    }

    private static void Remove(TaikoToken[] tokens, List<int> run, bool[]? keep)
    {
        if (keep is null)
            return; // no way to cut it (cannot happen with a limit of one or more): leave the run as it is
        for (var k = 0; k < run.Count; k++)
            if (!keep[k])
                tokens[run[k]] = TaikoToken.None;
    }

    /// <summary>
    /// The model's log-odds of a rest at each note of a run, relative to the run's typical cut candidate — the median
    /// over its notes off the alignment grid (<paramref name="alignLevel"/>), whose removal leaves pieces on it.
    /// </summary>
    private static double[] RelativeRest(List<int> run, int alignLevel, IReadOnlyList<int> levels, IReadOnlyList<float> restProbability)
    {
        var logits = new double[run.Count];
        for (var k = 0; k < run.Count; k++)
        {
            var p = Math.Clamp((double)restProbability[run[k]], 1e-6, 1.0 - 1e-6);
            logits[k] = Math.Log(p / (1.0 - p));
        }
        var candidates = Enumerable.Range(0, run.Count).Where(k => levels[run[k]] > alignLevel).Select(k => logits[k]).ToArray();
        if (candidates.Length == 0)
            candidates = logits;
        Array.Sort(candidates);
        var median = candidates[candidates.Length / 2];
        for (var k = 0; k < logits.Length; k++)
            logits[k] -= median;
        return logits;
    }

    private static bool IsFinisher(TaikoToken token) => token is TaikoToken.LargeDon or TaikoToken.LargeKat;

    /// <summary>The log of the probability of a burst of <paramref name="length"/> notes (<see cref="BurstMix"/>).</summary>
    private static double LogBurstWeight(int length) => Math.Log((length < BurstMix.Length
        ? BurstMix[length]
        : LongBurstWeight * (1.0 - LongBurstDecay) * Math.Pow(LongBurstDecay, length - BurstMix.Length)) / BurstTotal);

    /// <summary>
    /// Draws which notes of a 1/4 run to keep: bursts of at most <paramref name="longest"/> notes, more than
    /// <paramref name="span"/> ticks apart, each burst as likely as human bursts of its length are
    /// (<see cref="BurstMix"/>), less so if the burst before had the same length (<see cref="RepeatWeight"/>), and
    /// each removed note weighted by how much more than usual the model expected a rest there. The run's first and
    /// last notes are kept. Forward pass: for each possible burst start and length of the burst before it, the total
    /// weight of every way to cut the notes before it; backward pass: the last burst, then each one before it, drawn
    /// by weight.
    /// </summary>
    private static bool[]? SampleBursts(TaikoToken[] tokens, List<int> run, int span, int longest,
        IReadOnlyList<int> levels, IReadOnlyList<float> restProbability, Random random)
    {
        var m = run.Count;
        var rest = RelativeRest(run, 3, levels, restProbability);
        var removeWeight = new double[m + 1]; // prefix sums of each note's log-weight of being removed
        for (var k = 0; k < m; k++)
            removeWeight[k + 1] = removeWeight[k] + RestWeight * rest[k] + (IsFinisher(tokens[run[k]]) ? FinisherLogWeight : 0.0);
        double Gap(int end, int next) => removeWeight[next] - removeWeight[end + 1];
        // A burst's log-weight after one of length class `before` (0: none).
        double Burst(int before, int length) =>
            LogBurstWeight(length) + (length >= 2 && before == Class(length) ? Math.Log(RepeatWeight) : 0.0);

        // forward[i, c]: log of the total weight of the ways to cut notes [0, i) with a burst starting at note i after
        // one of length class c.
        var forward = new double[m, LengthClasses + 1];
        for (var i = 0; i < m; i++)
            for (var c = 0; c <= LengthClasses; c++)
                forward[i, c] = double.NegativeInfinity;
        forward[0, 0] = 0.0;
        var lasts = new List<(int Start, int Before)>();
        var lastWeights = new List<double>();
        for (var i = 0; i < m; i++)
            for (var before = 0; before <= LengthClasses; before++)
            {
                if (double.IsNegativeInfinity(forward[i, before]))
                    continue;
                for (var j = i; j < m && j - i < longest; j++)
                {
                    var burst = forward[i, before] + Burst(before, j - i + 1);
                    if (j == m - 1)
                    {
                        lasts.Add((i, before));
                        lastWeights.Add(burst);
                        break;
                    }
                    var length = Class(j - i + 1);
                    foreach (var next in NextStarts(run, j, span))
                        forward[next, length] = LogAdd(forward[next, length], burst + Gap(j, next));
                }
            }
        if (lasts.Count == 0)
            return null;

        var keep = new bool[m];
        var (start, previous) = lasts[Draw(lastWeights, random)];
        for (var k = start; k < m; k++)
            keep[k] = true;
        while (start > 0)
        {
            // The burst before: its length is in class `previous`, and a gap leads from its end to `start`.
            var options = new List<(int Start, int End, int Before)>();
            var weights = new List<double>();
            for (var j = start - 2; j >= 0 && run[start] - run[j] <= 2 * span; j--)
            {
                if (run[start] - run[j] <= span)
                    continue;
                for (var i = j; i >= 0 && j - i < longest; i--)
                {
                    if (Class(j - i + 1) != previous)
                        continue;
                    for (var before = 0; before <= LengthClasses; before++)
                    {
                        if (double.IsNegativeInfinity(forward[i, before]))
                            continue;
                        options.Add((i, j, before));
                        weights.Add(forward[i, before] + Burst(before, j - i + 1) + Gap(j, start));
                    }
                }
            }
            var chosen = options[Draw(weights, random)];
            for (var k = chosen.Start; k <= chosen.End; k++)
                keep[k] = true;
            (start, previous) = (chosen.Start, chosen.Before);
        }
        return keep;
    }

    /// <summary>A burst length's class for <see cref="RepeatWeight"/>: lengths past <see cref="LengthClasses"/> share one.</summary>
    private static int Class(int length) => Math.Min(length, LengthClasses);

    /// <summary>The notes a burst ending at note <paramref name="end"/> may be followed by: a gap over one span, at most two.</summary>
    private static IEnumerable<int> NextStarts(List<int> run, int end, int span)
    {
        for (var next = end + 2; next < run.Count && run[next] - run[end] <= 2 * span; next++)
            if (run[next] - run[end] > span)
                yield return next;
    }

    private static double LogAdd(double a, double b) =>
        double.IsNegativeInfinity(a) ? b
        : double.IsNegativeInfinity(b) ? a
        : Math.Max(a, b) + Math.Log(1.0 + Math.Exp(-Math.Abs(a - b)));

    /// <summary>An index drawn with probability proportional to e^weight.</summary>
    private static int Draw(List<double> logWeights, Random random)
    {
        var max = logWeights.Max();
        var total = logWeights.Sum(w => Math.Exp(w - max));
        var r = random.NextDouble() * total;
        for (var k = 0; k < logWeights.Count; k++)
        {
            r -= Math.Exp(logWeights[k] - max);
            if (r <= 0)
                return k;
        }
        return logWeights.Count - 1;
    }

    /// <summary>
    /// Picks the cheapest set of notes to remove from one 1/2 run so every piece left has at most the limit's longest
    /// length and pieces are more than <paramref name="span"/> ticks apart (dynamic programming over where each
    /// piece starts). A removed note costs more the less the model expected a rest there; pieces past the burst
    /// length cost more the longer they are. The run's first note is always kept.
    /// </summary>
    private static bool[]? CutPhrases(TaikoToken[] tokens, List<int> run, int span, RunLimit limit, int alignLevel,
        IReadOnlyList<int> levels, IReadOnlyList<float> restProbability)
    {
        var m = run.Count;
        var rest = RelativeRest(run, alignLevel, levels, restProbability);
        var removeCost = new double[m + 1]; // prefix sums of each note's removal cost
        for (var k = 0; k < m; k++)
        {
            var cost = 1.0 + 1.0 / (1.0 + Math.Exp(rest[k])) + (IsFinisher(tokens[run[k]]) ? FinisherPenalty : 0.0);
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
                foreach (var next in NextStarts(run, j, span))
                {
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
            return null;

        var keep = new bool[m];
        for (var piece = final; ; piece = from[piece.Start])
        {
            for (var k = piece.Start; k <= piece.End; k++)
                keep[k] = true;
            if (piece.Start == 0)
                break;
        }
        return keep;
    }
}
