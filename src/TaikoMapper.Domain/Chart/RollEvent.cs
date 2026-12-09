namespace TaikoMapper.Domain.Chart;

/// <summary>The two kinds of roll: notes held over a span rather than hit once.</summary>
public enum RollKind
{
    /// <summary>A drum roll (yellow bar): hit as often as you like until it ends. Maps to an osu! <c>DrumRoll</c>.</summary>
    DrumRoll,

    /// <summary>A swell (denden): alternate don and kat a set number of times before it ends. Maps to an osu! <c>Swell</c>.</summary>
    Swell,
}

/// <summary>A drum roll or swell: where it starts and ends, and whether a drum roll is the large (strong) kind.</summary>
/// <param name="StartMs">Start time in milliseconds.</param>
/// <param name="EndMs">End time in milliseconds (after <paramref name="StartMs"/>).</param>
/// <param name="Kind">Drum roll or swell.</param>
/// <param name="IsStrong">True for a large drum roll (swells have no large kind).</param>
public readonly record struct RollEvent(double StartMs, double EndMs, RollKind Kind, bool IsStrong = false)
{
    public double DurationMs => EndMs - StartMs;
}
