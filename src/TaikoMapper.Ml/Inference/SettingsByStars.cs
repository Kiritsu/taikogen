using TaikoMapper.Beatmap.Conversion;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// The OD, HP drain and slider multiplier human mappers give a difficulty of a star rating, from the corpus: 15,974
/// taiko maps rated by the pinned calculator. OD rises from 3 at 1 star to 9 at 10, HP falls from 8 to 4, both
/// in steps of 0.5, as human maps have them (94% of them are whole or halves). The slider multiplier stays 1.4, the
/// value 89% of the corpus uses.
/// </summary>
/// <remarks>
/// The curves go through the corpus's median and mean, every half star, smoothed and made monotonic. Per-author
/// offsets were tried and dropped: fitted on 80% of the sets, they moved the OD error on the rest from 0.373 to 0.371
/// and the HP error from 0.678 to 0.65. A map's creator is its set's host, so a guest difficulty counts as the host's.
/// OD moves the star rating only a little (human maps: +0.007 stars on average at OD 7, +0.04 at OD 9) and HP not at
/// all; generation rates every attempt with these settings, so the target is met as written.
/// </remarks>
public static class SettingsByStars
{
    private static readonly (double Stars, double Value)[] OverallDifficulty =
        [(1, 3.0), (2, 3.7), (3, 4.7), (4, 5.45), (5, 6.0), (6, 6.45), (7, 6.95), (8, 7.4), (9, 8.1), (10, 8.75)];

    private static readonly (double Stars, double Value)[] DrainRate =
        [(1, 8.2), (2, 7.4), (3, 6.4), (4, 5.9), (6, 5.75), (7, 5.4), (8, 5.05), (9, 4.7), (10, 4.0)];

    public const double SliderMultiplier = 1.4;

    /// <summary>The settings for a difficulty of <paramref name="stars"/> (flat below 1 star and above 10).</summary>
    public static DifficultySettings For(double stars)
    {
        if (!double.IsFinite(stars))
            throw new ArgumentOutOfRangeException(nameof(stars), stars, "The star rating must be a number.");
        return new DifficultySettings(Half(At(OverallDifficulty, stars)), Half(At(DrainRate, stars)), SliderMultiplier);
    }

    private static double Half(double value) => Math.Round(value * 2.0, MidpointRounding.AwayFromZero) / 2.0;

    private static double At((double Stars, double Value)[] curve, double stars)
    {
        if (stars <= curve[0].Stars)
            return curve[0].Value;
        if (stars >= curve[^1].Stars)
            return curve[^1].Value;
        var upper = Array.FindIndex(curve, p => p.Stars > stars);
        var (a, b) = (curve[upper - 1], curve[upper]);
        return a.Value + (b.Value - a.Value) * (stars - a.Stars) / (b.Stars - a.Stars);
    }
}
