namespace TaikoMapper.Beatmap.Conversion;

/// <summary>
/// What a difficulty is written with besides its notes and timing: the overall difficulty (OD, "Accuracy" in the
/// editor: how tight the hit windows are), the HP drain rate and the slider multiplier (the base scroll speed).
/// </summary>
/// <remarks>
/// <see cref="Default"/> is what osu! gives a new beatmap (<see cref="osu.Game.Beatmaps.BeatmapDifficulty"/>): OD 5,
/// HP 5, slider multiplier 1.4. The star rating moves a little with OD (the hit windows enter the calculation), not
/// with HP; a map with one scroll speed throughout rates the same at any slider multiplier.
/// </remarks>
public sealed record DifficultySettings(double OverallDifficulty, double DrainRate, double SliderMultiplier)
{
    public static DifficultySettings Default { get; } = new(5.0, 5.0, 1.4);

    /// <summary>Throws unless every value is within what osu! accepts (OD and HP 0–10, slider multiplier 0.4–3.6).</summary>
    public void Validate()
    {
        if (!(OverallDifficulty is >= 0.0 and <= 10.0))
            throw new ArgumentOutOfRangeException(nameof(OverallDifficulty), OverallDifficulty, "OD goes from 0 to 10.");
        if (!(DrainRate is >= 0.0 and <= 10.0))
            throw new ArgumentOutOfRangeException(nameof(DrainRate), DrainRate, "HP drain goes from 0 to 10.");
        if (!(SliderMultiplier is >= 0.4 and <= 3.6))
            throw new ArgumentOutOfRangeException(nameof(SliderMultiplier), SliderMultiplier, "The slider multiplier goes from 0.4 to 3.6.");
    }
}
