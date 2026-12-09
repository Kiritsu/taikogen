using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// Makes a chart easier than the model goes on its own, by removing notes. Notes are taken strongest
/// metrical position first — downbeat, half-bar, beat, half-beat… (finishers, then louder onsets, first
/// within a level) — and one is kept only if no kept note lies closer than a minimum gap. The result
/// stays on the beat structure with regular spacing, as easy difficulties are, and gets sparser as the
/// gap grows. Used when even the model's easiest setting overshoots an easy target (fast songs).
/// Drum rolls and swells are kept as they are (easy difficulties have them too), and notes keep the same
/// gap from them as from each other.
/// </summary>
public static class NoteThinner
{
    /// <summary>The largest gap the difficulty search tries, in ms.</summary>
    public const double MaxGapMs = 1500.0;

    /// <summary>
    /// How strong a position in the bar is (0 = strongest): 0 downbeat, 1 half-bar, 2 beat, 3 half-beat,
    /// 4 quarter or third of a beat, 5 sixth or eighth, 6 anything finer.
    /// </summary>
    /// <param name="tickInSegment">Ticks since the timing segment started (segments start on a bar).</param>
    public static int MetricLevel(int tickInSegment, int ticksPerBeat, int beatsPerMeasure)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tickInSegment);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerBeat);

        var bar = ticksPerBeat * Math.Max(1, beatsPerMeasure);
        if (tickInSegment % bar == 0)
            return 0;
        if (beatsPerMeasure % 2 == 0 && tickInSegment % (bar / 2) == 0)
            return 1;
        if (tickInSegment % ticksPerBeat == 0)
            return 2;
        if (OnSubdivision(tickInSegment, ticksPerBeat, 2))
            return 3;
        if (OnSubdivision(tickInSegment, ticksPerBeat, 4) || OnSubdivision(tickInSegment, ticksPerBeat, 3))
            return 4;
        if (OnSubdivision(tickInSegment, ticksPerBeat, 8) || OnSubdivision(tickInSegment, ticksPerBeat, 6))
            return 5;
        return 6;
    }

    /// <summary>
    /// Returns a copy of <paramref name="tokens"/> where no two notes are closer than
    /// <paramref name="minGapMs"/> and at most <paramref name="maxNotes"/> remain, keeping the strongest
    /// notes (see the class remarks). The gap moves density in coarse steps (every beat, every two
    /// beats…); the budget fills in between them. A gap of 0 with no budget keeps every note.
    /// </summary>
    public static TaikoToken[] Thin(
        IReadOnlyList<TaikoToken> tokens,
        IReadOnlyList<double> tickTimesMs,
        IReadOnlyList<int> metricLevels,
        IReadOnlyList<float> onsetStrength,
        double minGapMs,
        int maxNotes = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(tickTimesMs);
        ArgumentNullException.ThrowIfNull(metricLevels);
        ArgumentNullException.ThrowIfNull(onsetStrength);
        if (tickTimesMs.Count != tokens.Count || metricLevels.Count != tokens.Count || onsetStrength.Count != tokens.Count)
            throw new ArgumentException("tokens, tick times, metric levels and onset strengths must be the same length.");
        ArgumentOutOfRangeException.ThrowIfNegative(minGapMs);
        ArgumentOutOfRangeException.ThrowIfNegative(maxNotes);

        var result = new TaikoToken[tokens.Count];
        if (minGapMs == 0 && maxNotes == int.MaxValue)
        {
            for (var t = 0; t < result.Length; t++)
                result[t] = tokens[t];
            return result;
        }

        var kept = new bool[tokens.Count];
        for (var t = 0; t < tokens.Count; t++)
        {
            if (TaikoTokens.IsRollStart(tokens[t]) || TaikoTokens.IsHold(tokens[t]))
            {
                kept[t] = true;
                result[t] = tokens[t];
            }
        }

        var candidates = Enumerable.Range(0, tokens.Count)
            .Where(t => TaikoTokens.IsHit(tokens[t]))
            .OrderBy(t => metricLevels[t])
            .ThenByDescending(t => tokens[t] is TaikoToken.LargeDon or TaikoToken.LargeKat)
            .ThenByDescending(t => onsetStrength[t])
            .ThenBy(t => t);

        var keptCount = 0;
        foreach (var tick in candidates)
        {
            if (keptCount == maxNotes)
                break;
            if (minGapMs > 0 && HasKeptNoteWithin(kept, tickTimesMs, tick, minGapMs))
                continue;
            kept[tick] = true;
            result[tick] = tokens[tick];
            keptCount++;
        }
        return result;
    }

    private static bool OnSubdivision(int tick, int ticksPerBeat, int parts) =>
        ticksPerBeat % parts == 0 && tick % (ticksPerBeat / parts) == 0;

    private static bool HasKeptNoteWithin(bool[] kept, IReadOnlyList<double> timesMs, int tick, double gapMs)
    {
        for (var j = tick - 1; j >= 0 && timesMs[tick] - timesMs[j] < gapMs - 1e-6; j--)
            if (kept[j])
                return true;
        for (var j = tick + 1; j < kept.Length && timesMs[j] - timesMs[tick] < gapMs - 1e-6; j++)
            if (kept[j])
                return true;
        return false;
    }
}
