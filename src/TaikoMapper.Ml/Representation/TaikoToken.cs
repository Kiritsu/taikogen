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

    /// <summary>
    /// Each token's weight in training's loss ([<paramref name="vocab"/>]): <paramref name="fillerWeight"/> for no note and a
    /// roll's hold, 1 for every placed token (hits, roll starts). Only the dominant filler is down-weighted, so placed
    /// tokens keep their natural rates against each other and finishers stay rare (inverse frequency over every class
    /// floods maps with the rarest token, finishers). A hold weighs as an empty tick, so where a roll ends is learned at
    /// its natural odds. The model so learns placed tokens' odds against filler scaled up by 1 / <paramref name="fillerWeight"/>.
    /// </summary>
    public static float[] ClassWeights(int vocab, float fillerWeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(vocab, HitsOnly);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fillerWeight);
        var weights = new float[vocab];
        for (var v = 0; v < vocab; v++)
            weights[v] = v == (int)TaikoToken.None || IsHold((TaikoToken)v) ? fillerWeight : 1f;
        return weights;
    }

    /// <summary>
    /// How much rarer than the model's probability (training's class weights divided out) generation makes a drum roll
    /// start. Measured with model-v4 on 32 songs at 2.5, 4.5 and 6★ (generic style, seed 1): undamped, maps started 1.91
    /// drum rolls each, at every difficulty alike, where the human maps of the same songs started 0.66; damped ×0.35 they
    /// started 0.46, and ×0.45 0.71. Our guess at the excess: notes are sharpened around the drum-roll draw, which leaves
    /// more of the gaps a roll starts in than the model saw in training. Fitted to model-v4: a model's config can carry its
    /// own (<see cref="Model.ModelConfig.DrumRollRate"/>), and this is the default for one that doesn't.
    /// </summary>
    public const float DrumRollDamping = 0.45f;

    /// <summary>
    /// How much likelier than the model's probability (training's class weights divided out) generation makes a swell start.
    /// Generation only lets swells be over calm audio (<see cref="Inference.SwellMask"/>), which takes away most of the ticks
    /// where the model would start one. Measured with model-v4 at 2.5, 4.5 and 6★ (generic style, seed 1): at the model's
    /// own rate, maps of 32 songs had 0.82 swells each and maps of 24 other songs 0.68, against 0.78 and 1.19 before swells
    /// were confined (human maps of the same songs: 1.95 and 2.36); ×1.7, 1.14 and 1.10, with no more of them where a human
    /// maps notes. Fitted to model-v4: a model's config can carry its own (<see cref="Model.ModelConfig.SwellRate"/>), and
    /// this is the default for one that doesn't.
    /// </summary>
    public const float SwellBoost = 1.7f;

    /// <summary>
    /// Which tokens generation samples at the corpus's own rate, untouched by the temperature ([<paramref name="vocab"/>]):
    /// the drum-roll starts, and a swell's start and hold. A drum roll could start on any of many ticks, each with a tiny
    /// probability, and a temperature below 1 shrinks tiny probabilities far more than large ones: at the default 0.8,
    /// model-v4 started 0.26 drum rolls a map where human maps of the same 32 songs had 0.66. A swell's start is as rare.
    /// Its hold is the opposite, the likely token inside a swell, which the temperature makes likelier still, so swells
    /// lasted longer than the model meant: over calm audio, a tenth of them were 31 beats or longer on those 32 songs and
    /// 15 on 24 others; with the hold drawn at its own rate, 13 and 12.5 (human maps of the same songs: 12 and 13.5). Null
    /// when the vocabulary has no rolls. See <see cref="UnsharpenedWeights"/> for their rate.
    /// </summary>
    public static bool[]? Unsharpened(int vocab)
    {
        if (vocab <= HitsOnly)
            return null;
        if (vocab != Count)
            throw new ArgumentOutOfRangeException(nameof(vocab), vocab, $"Expected {HitsOnly} or {Count} tokens.");

        var unsharpened = new bool[vocab];
        unsharpened[(int)TaikoToken.DrumRoll] = unsharpened[(int)TaikoToken.LargeDrumRoll] = true;
        unsharpened[(int)TaikoToken.Swell] = unsharpened[(int)TaikoToken.SwellHold] = true;
        return unsharpened;
    }

    /// <summary>
    /// What the <see cref="Unsharpened"/> draw divides each token's probability by ([<paramref name="vocab"/>]): training's
    /// <see cref="ClassWeights"/>, to undo their skew, with drum-roll starts made <paramref name="drumRollRate"/> times and
    /// swell starts <paramref name="swellRate"/> times as likely (model-v4's <see cref="DrumRollDamping"/> and
    /// <see cref="SwellBoost"/> unless given).
    /// </summary>
    public static float[] UnsharpenedWeights(int vocab, float fillerWeight, float drumRollRate = DrumRollDamping, float swellRate = SwellBoost)
    {
        if (!(drumRollRate > 0) || !float.IsFinite(drumRollRate))
            throw new ArgumentOutOfRangeException(nameof(drumRollRate), drumRollRate, "Must be a positive number.");
        if (!(swellRate > 0) || !float.IsFinite(swellRate))
            throw new ArgumentOutOfRangeException(nameof(swellRate), swellRate, "Must be a positive number.");

        var weights = ClassWeights(vocab, fillerWeight);
        if (vocab > HitsOnly)
        {
            weights[(int)TaikoToken.DrumRoll] = weights[(int)TaikoToken.LargeDrumRoll] = 1f / drumRollRate;
            weights[(int)TaikoToken.Swell] = 1f / swellRate;
        }
        return weights;
    }

    /// <summary>
    /// What the temperature draw multiplies each token's probability by ([<paramref name="vocab"/>]): finishers (a big don
    /// or kat) by <paramref name="finisherRate"/>, every other token by 1. Null when <paramref name="finisherRate"/> is 1,
    /// which leaves the draw as it is.
    /// </summary>
    public static float[]? SharpenedScales(int vocab, float finisherRate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(vocab, HitsOnly);
        if (!(finisherRate > 0) || !float.IsFinite(finisherRate))
            throw new ArgumentOutOfRangeException(nameof(finisherRate), finisherRate, "Must be a positive number.");
        if (finisherRate == 1f)
            return null;

        var scales = new float[vocab];
        Array.Fill(scales, 1f);
        scales[(int)TaikoToken.LargeDon] = scales[(int)TaikoToken.LargeKat] = finisherRate;
        return scales;
    }
}
