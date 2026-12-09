namespace TaikoMapper.Ml.Representation;

/// <summary>
/// The per-tick vocabulary the sequence model reads and writes: what a grid tick carries — a
/// don/kat circle (optionally the large "finisher" variant), the start of a drum roll or swell, a
/// tick inside one, or nothing.
/// </summary>
/// <remarks>
/// A roll is its start token followed by one hold token per tick up to the tick it ends on, so the
/// previous token always says whether the model is inside a roll. Models trained before rolls existed
/// know only the first five tokens (<see cref="TaikoTokens.HitsOnly"/>).
/// </remarks>
public enum TaikoToken
{
    /// <summary>Empty tick — no note.</summary>
    None = 0,

    /// <summary>Don (red / centre).</summary>
    Don = 1,

    /// <summary>Kat (blue / rim).</summary>
    Kat = 2,

    /// <summary>Large (finisher) don.</summary>
    LargeDon = 3,

    /// <summary>Large (finisher) kat.</summary>
    LargeKat = 4,

    /// <summary>A drum roll starts on this tick.</summary>
    DrumRoll = 5,

    /// <summary>A large (strong) drum roll starts on this tick.</summary>
    LargeDrumRoll = 6,

    /// <summary>A swell starts on this tick.</summary>
    Swell = 7,

    /// <summary>Inside a drum roll: it lasts at least until this tick.</summary>
    RollHold = 8,

    /// <summary>Inside a swell: it lasts at least until this tick.</summary>
    SwellHold = 9,
}

/// <summary>Facts about <see cref="TaikoToken"/>s.</summary>
public static class TaikoTokens
{
    /// <summary>The vocabulary of models trained before rolls: none and the four hits.</summary>
    public const int HitsOnly = 5;

    /// <summary>The full vocabulary, with drum rolls and swells.</summary>
    public const int Count = 10;

    /// <summary>A don/kat circle, small or large.</summary>
    public static bool IsHit(TaikoToken token) => token is TaikoToken.Don or TaikoToken.Kat or TaikoToken.LargeDon or TaikoToken.LargeKat;

    /// <summary>The first tick of a drum roll or swell.</summary>
    public static bool IsRollStart(TaikoToken token) => token is TaikoToken.DrumRoll or TaikoToken.LargeDrumRoll or TaikoToken.Swell;

    /// <summary>A tick inside a drum roll or swell, after its start.</summary>
    public static bool IsHold(TaikoToken token) => token is TaikoToken.RollHold or TaikoToken.SwellHold;

    /// <summary>The hold token that continues a roll started by <paramref name="start"/>.</summary>
    public static TaikoToken HoldOf(TaikoToken start) => start switch
    {
        TaikoToken.DrumRoll or TaikoToken.LargeDrumRoll => TaikoToken.RollHold,
        TaikoToken.Swell => TaikoToken.SwellHold,
        _ => throw new ArgumentOutOfRangeException(nameof(start), start, "Not the start of a roll."),
    };

    /// <summary>
    /// Which token may follow which, as a [<paramref name="vocab"/> + 1, <paramref name="vocab"/>] row-major table
    /// (the extra row is the start of the sequence): a roll start must be followed by its hold, and a hold may only
    /// follow its own roll's start or hold. Everything else may follow anything. Null when the vocabulary has no
    /// rolls, so nothing needs constraining.
    /// </summary>
    public static bool[]? Transitions(int vocab)
    {
        if (vocab <= HitsOnly)
            return null;
        if (vocab != Count)
            throw new ArgumentOutOfRangeException(nameof(vocab), vocab, $"Expected {HitsOnly} or {Count} tokens.");

        var allowed = new bool[(vocab + 1) * vocab];
        for (var previous = 0; previous <= vocab; previous++)
        {
            for (var next = 0; next < vocab; next++)
            {
                var p = (TaikoToken)previous; // previous == vocab is the start of the sequence: not a roll
                var n = (TaikoToken)next;
                bool ok;
                if (previous < vocab && IsRollStart(p))
                    ok = n == HoldOf(p);
                else if (IsHold(n))
                    ok = previous < vocab && p == n;
                else
                    ok = true;
                allowed[previous * vocab + next] = ok;
            }
        }
        return allowed;
    }
}
