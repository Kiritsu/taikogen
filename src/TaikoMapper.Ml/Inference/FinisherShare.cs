using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// Keeps a chart's finishers at a given share of its hits. Asked for more quarter-beat bursts, a difficulty's search
/// lowers the conditioning to make room for them, and the model, playing as for an easier map, places more finishers
/// (at the ratings of 21 human maps of 4–6★: 4.5% of hits, 6.2% with <see cref="GenerationOptions.Bursts"/> at 0.3); asked
/// for fewer, it raises the conditioning and places fewer. So such a chart gets back the share the same difficulty has
/// without the setting: the finishers the model found least likely to be big are made small, or, when there are too
/// few, the small hits it found likeliest to be big are made big. The rhythm stays as it is.
/// </summary>
internal static class FinisherShare
{
    /// <summary>The share of a chart's hits that are finishers (0 without hits).</summary>
    public static double Of(IReadOnlyList<TaikoToken> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        int hits = 0, finishers = 0;
        foreach (var token in tokens)
        {
            if (TaikoTokens.IsHit(token))
                hits++;
            if (IsFinisher(token))
                finishers++;
        }
        return hits == 0 ? 0.0 : (double)finishers / hits;
    }

    /// <param name="tokens">The chart.</param>
    /// <param name="share">The share of its hits that should be finishers, from 0 to 1.</param>
    /// <param name="probabilities">The model's own probability of each token per tick ([ticks × vocab]), as it decoded.</param>
    /// <param name="vocab">The model's vocabulary size.</param>
    public static TaikoToken[] Match(IReadOnlyList<TaikoToken> tokens, double share, ReadOnlySpan<float> probabilities, int vocab)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        if (probabilities.Length != tokens.Count * vocab)
            throw new ArgumentException("Expected one row of probabilities per tick.", nameof(probabilities));
        if (!double.IsFinite(share) || share is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(share), share, "The share is between 0 and 1.");

        var result = tokens.ToArray();
        var big = new List<(int Tick, float BigChance)>();
        var small = new List<(int Tick, float BigChance)>();
        for (var t = 0; t < result.Length; t++)
        {
            if (!TaikoTokens.IsHit(result[t]))
                continue;
            var chance = BigChance(probabilities.Slice(t * vocab, vocab), result[t]);
            (IsFinisher(result[t]) ? big : small).Add((t, chance));
        }

        var wanted = (int)Math.Round(share * (big.Count + small.Count));
        if (big.Count > wanted)
            foreach (var (tick, _) in big.OrderBy(n => n.BigChance).ThenBy(n => n.Tick).Take(big.Count - wanted))
                result[tick] = result[tick] == TaikoToken.LargeDon ? TaikoToken.Don : TaikoToken.Kat;
        else if (big.Count < wanted)
            foreach (var (tick, _) in small.OrderByDescending(n => n.BigChance).ThenBy(n => n.Tick).Take(wanted - big.Count))
                result[tick] = result[tick] == TaikoToken.Don ? TaikoToken.LargeDon : TaikoToken.LargeKat;
        return result;
    }

    private static bool IsFinisher(TaikoToken token) => token is TaikoToken.LargeDon or TaikoToken.LargeKat;

    /// <summary>The model's chance that a hit of this colour on the tick is big.</summary>
    private static float BigChance(ReadOnlySpan<float> row, TaikoToken hit)
    {
        var don = hit is TaikoToken.Don or TaikoToken.LargeDon;
        var large = row[(int)(don ? TaikoToken.LargeDon : TaikoToken.LargeKat)];
        var plain = row[(int)(don ? TaikoToken.Don : TaikoToken.Kat)];
        return large + plain > 0 ? large / (large + plain) : 0f;
    }
}
