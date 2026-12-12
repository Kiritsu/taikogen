using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// Makes a decoded chart play more quarter-beat bursts, or fewer, where the model itself found them likeliest.
/// <list type="bullet">
/// <item><b>More</b> (<c>amount</c> &gt; 0): an empty quarter off-beat between two notes half a beat apart may take a
/// note, turning "x · x" into a three-note burst, and a half-beat stream into a quarter-beat one. Of those off-beats, the
/// share <c>amount</c> where the model gave a rest the least chance as it decoded get the hit it found likeliest there.</item>
/// <item><b>Fewer</b> (<c>amount</c> &lt; 0): a note on a quarter off-beat with notes a quarter beat either side may
/// go, turning a burst back into half beats. Of those notes, the share −<c>amount</c> where the model gave a rest the
/// most chance are removed. Finishers stay.</item>
/// </list>
/// The difficulty search still hits its target, so more bursts come with fewer notes elsewhere.
/// </summary>
internal static class BurstFiller
{
    /// <param name="tokens">The decoded chart.</param>
    /// <param name="quarterOffBeat">Per tick, whether it is a quarter beat off the half-beat grid.</param>
    /// <param name="step">A quarter beat, in ticks.</param>
    /// <param name="probabilities">The model's own probability of each token per tick ([ticks × vocab]), as it decoded.</param>
    /// <param name="vocab">The model's vocabulary size.</param>
    /// <param name="amount">From −1 (every candidate note removed) to 1 (every candidate off-beat filled); 0 changes nothing.</param>
    public static TaikoToken[] Apply(
        IReadOnlyList<TaikoToken> tokens, IReadOnlyList<bool> quarterOffBeat, int step, ReadOnlySpan<float> probabilities, int vocab, double amount)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        ArgumentNullException.ThrowIfNull(quarterOffBeat);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(step);
        if (quarterOffBeat.Count != tokens.Count || probabilities.Length != tokens.Count * vocab)
            throw new ArgumentException("Expected one off-beat flag and one row of probabilities per tick.");
        if (!double.IsFinite(amount) || amount is < -1 or > 1)
            throw new ArgumentOutOfRangeException(nameof(amount), amount, "The amount is between −1 and 1.");

        var result = tokens.ToArray();
        if (amount == 0)
            return result;

        bool HitAt(int t) => t >= 0 && t < result.Length && TaikoTokens.IsHit(result[t]);
        bool EmptyBetween(int from, int to)
        {
            for (var t = from + 1; t < to; t++)
                if (result[t] != TaikoToken.None)
                    return false;
            return true;
        }

        // (tick, the model's chance of a rest there)
        var candidates = new List<(int Tick, float RestChance)>();
        for (var t = step; t + step < result.Length; t++)
        {
            if (!quarterOffBeat[t] || !HitAt(t - step) || !HitAt(t + step))
                continue;
            var rest = probabilities[t * vocab];
            if (amount > 0 && result[t] == TaikoToken.None && EmptyBetween(t - step, t + step))
                candidates.Add((t, rest));
            else if (amount < 0 && result[t] is TaikoToken.Don or TaikoToken.Kat
                     && EmptyBetween(t - step, t) && EmptyBetween(t, t + step))
                candidates.Add((t, rest));
        }

        var count = (int)Math.Round(Math.Abs(amount) * candidates.Count);
        var chosen = amount > 0
            ? candidates.OrderBy(c => c.RestChance).ThenBy(c => c.Tick).Take(count)
            : candidates.OrderByDescending(c => c.RestChance).ThenBy(c => c.Tick).Take(count);
        foreach (var (tick, _) in chosen)
            result[tick] = amount > 0 ? LikeliestHit(probabilities.Slice(tick * vocab, vocab)) : TaikoToken.None;
        return result;
    }

    /// <summary>The small hit (don or kat) the model found likelier on a tick.</summary>
    private static TaikoToken LikeliestHit(ReadOnlySpan<float> probabilities) =>
        probabilities[(int)TaikoToken.Kat] > probabilities[(int)TaikoToken.Don] ? TaikoToken.Kat : TaikoToken.Don;
}
