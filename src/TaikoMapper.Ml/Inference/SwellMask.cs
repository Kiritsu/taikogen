using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// Where generation lets a swell be: only over <b>calm</b> audio — a held note, a break, the end of the song — never
/// across a stretch with a rhythm to play. A player can finish a swell much sooner than it lasts (it ends once hit
/// enough times), so a swell over a busy stretch leaves a hole with nothing to play while the song goes on. Applied
/// while decoding, as per-tick rows for <see cref="Runtime.StyleDecoder.Decode"/>, not after: where a swell may not be,
/// the model writes what it otherwise would, usually the rhythm.
/// </summary>
/// <remarks>
/// A tick is calm when the onset strength averaged over ±½ beat is below <see cref="CalmThreshold"/> × the song's mean.
/// A swell only goes on while calm lasts, and ends <see cref="LeadBeats"/> before the music picks up, so the next note
/// doesn't follow it at once; it only starts where that leaves it at least <see cref="MinBeats"/>, so a short one still
/// fits a pocket of calm in the middle of a song.
/// </remarks>
public static class SwellMask
{
    /// <summary>
    /// Below this fraction of the song's mean onset strength (±½ beat around a tick), the tick is calm. Onset strength tells
    /// where human maps have notes better than loudness or onset counts do: on 111 human maps of 32 songs, it was below
    /// 0.6× its mean on 11% of the ticks within ¼ beat of a note, and on 53% of those inside gaps of 2+ beats (on 84 maps
    /// of 24 other songs, 10% and 43%). With model-v4 on those 32 songs, the share of swell beats lying where the human map
    /// has notes fell from 82% unmasked to 25% with this at 0.8, 16% at 0.7 and 8% at 0.6.
    /// </summary>
    public const double CalmThreshold = 0.6;

    /// <summary>The shortest a swell may be, in beats: one only starts where it can last at least this long.</summary>
    public const double MinBeats = 0.5;

    /// <summary>
    /// How long before the music picks up a swell must end, in beats. Without it, 11% of swells on those 32 songs had a note
    /// less than ¼ beat after their end (human maps: under 1%); with it, 3% (1% on 24 other songs).
    /// </summary>
    public const double LeadBeats = 0.5;

    /// <summary>
    /// The per-tick rows for <see cref="Runtime.StyleDecoder.Decode"/> ([<see cref="TaikoTokens.Count"/>] each): null where a
    /// swell may start or go on; a row forbidding a swell's start where one couldn't last <paramref name="minBeats"/>; and a
    /// row forbidding a swell's start and its hold where it may not go on. Rows are shared between ticks.
    /// </summary>
    /// <param name="onsetStrength">Per tick, the song's onset strength (the model's <c>onset_strength</c> feature).</param>
    /// <param name="ticksPerBeat">Grid resolution.</param>
    /// <param name="calmThreshold">Below this fraction of the song's mean onset strength, a tick is calm.</param>
    /// <param name="minBeats">The shortest swell, in beats.</param>
    /// <param name="leadBeats">How long before the next tick that isn't calm a swell must end, in beats.</param>
    public static bool[]?[] Build(
        IReadOnlyList<float> onsetStrength, int ticksPerBeat,
        double calmThreshold = CalmThreshold, double minBeats = MinBeats, double leadBeats = LeadBeats)
    {
        ArgumentNullException.ThrowIfNull(onsetStrength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerBeat);
        ArgumentOutOfRangeException.ThrowIfNegative(minBeats);
        ArgumentOutOfRangeException.ThrowIfNegative(leadBeats);

        var activity = Activity(onsetStrength, ticksPerBeat);
        var noStart = Row(TaikoToken.Swell);
        var noSwell = Row(TaikoToken.Swell, TaikoToken.SwellHold);
        var minTicks = Math.Max(1, (int)Math.Round(minBeats * ticksPerBeat)); // a start needs at least one hold after it
        var leadTicks = (int)Math.Round(leadBeats * ticksPerBeat);

        var rows = new bool[]?[activity.Length];
        var calmAhead = 0; // consecutive calm ticks from t on
        for (var t = activity.Length - 1; t >= 0; t--)
        {
            calmAhead = activity[t] < calmThreshold ? calmAhead + 1 : 0;
            var room = calmAhead - leadTicks; // how many ticks from t on a swell may cover
            rows[t] = room <= 0 ? noSwell : room <= minTicks ? noStart : null;
        }
        return rows;
    }

    /// <summary>
    /// Per tick, how busy the song is: the onset strength averaged over ±½ beat, as a fraction of its mean over the song
    /// (all 0 for a silent song).
    /// </summary>
    public static double[] Activity(IReadOnlyList<float> onsetStrength, int ticksPerBeat)
    {
        ArgumentNullException.ThrowIfNull(onsetStrength);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ticksPerBeat);

        var n = onsetStrength.Count;
        var prefix = new double[n + 1];
        for (var t = 0; t < n; t++)
            prefix[t + 1] = prefix[t] + onsetStrength[t];

        var activity = new double[n];
        var mean = n == 0 ? 0.0 : prefix[n] / n;
        if (mean <= 0)
            return activity;

        var half = ticksPerBeat / 2;
        for (var t = 0; t < n; t++)
        {
            int from = Math.Max(0, t - half), to = Math.Min(n - 1, t + half);
            activity[t] = (prefix[to + 1] - prefix[from]) / (to - from + 1) / mean;
        }
        return activity;
    }

    private static bool[] Row(params TaikoToken[] forbidden)
    {
        var row = new bool[TaikoTokens.Count];
        Array.Fill(row, true);
        foreach (var token in forbidden)
            row[(int)token] = false;
        return row;
    }
}
