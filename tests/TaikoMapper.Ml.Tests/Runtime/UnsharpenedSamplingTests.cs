using NUnit.Framework;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Ml.Runtime.Weights;

namespace TaikoMapper.Ml.Tests.Runtime;

/// <summary>Tokens the decoder draws at the model's own probability, whatever the temperature.</summary>
public class UnsharpenedSamplingTests
{
    private const int Features = 3;
    private const int DModel = 4;
    private const int DHidden = 4;
    private const int Ticks = 20_000;

    /// <summary>
    /// A model whose logits ignore its input (zero head weights): no note 4, don, kat and drum-roll start 0, the rest
    /// out of reach. At temperature 1 a drum roll starts on 1 tick in 57.6, at 0.5 on 1 in 2,984.
    /// </summary>
    private static StyleModelRuntime FixedLogitModel()
    {
        var vocab = TaikoTokens.Count;
        var headBias = Enumerable.Repeat(-30f, vocab).ToArray();
        headBias[(int)TaikoToken.None] = 4f;
        headBias[(int)TaikoToken.Don] = headBias[(int)TaikoToken.Kat] = headBias[(int)TaikoToken.DrumRoll] = 0f;

        var weights = new StyleModelWeights(
            Features, DModel, DHidden, 1,
            new float[DModel * Features], new float[DModel], new float[DModel], new float[(vocab + 1) * DModel],
            new float[3 * DHidden * DModel], new float[3 * DHidden * DHidden], new float[3 * DHidden], new float[3 * DHidden],
            new float[vocab * DHidden], headBias);
        return new StyleModelRuntime(weights);
    }

    private static float[][] Rows() => [.. Enumerable.Range(0, Ticks).Select(_ => new float[Features])];

    private static int CountOf(int[] tokens, TaikoToken token) => tokens.Count(t => t == (int)token);

    [Test]
    public void A_drum_roll_starts_at_the_models_own_rate_however_sharp_the_temperature()
    {
        var model = FixedLogitModel();
        var decoder = model.CreateDecoder(model.StyleVector(0));

        var sharpened = decoder.Decode(Rows(), temperature: 0.5, seed: 3);
        var unsharpened = decoder.Decode(Rows(), temperature: 0.5, seed: 3, unsharpened: TaikoTokens.Unsharpened(model.Vocab));

        var expected = Ticks / 57.6; // ≈ 347
        Assert.That(CountOf(sharpened, TaikoToken.DrumRoll), Is.LessThan(30), "sharpened, a drum roll starts on about 7 ticks");
        Assert.That(CountOf(unsharpened, TaikoToken.DrumRoll), Is.InRange(0.8 * expected, 1.2 * expected));
        Assert.That(CountOf(unsharpened, TaikoToken.Don) + CountOf(unsharpened, TaikoToken.Kat), Is.LessThan(40),
            "everything else stays sharpened: about 13 notes");
    }

    [Test]
    public void The_draw_divides_trainings_class_weights_back_out()
    {
        var model = FixedLogitModel();
        var decoder = model.CreateDecoder(model.StyleVector(0));

        // No note weighed 0.2 in training, so the model overstates the rest's odds 5×: a drum roll's own rate is
        // 1 / (e⁴ / 0.2 + 3), 1 tick in 276, not 1 in 57.6.
        var tokens = decoder.Decode(Rows(), temperature: 0.5, seed: 3,
            unsharpened: TaikoTokens.Unsharpened(model.Vocab), weights: TaikoTokens.ClassWeights(model.Vocab, 0.2f));

        var expected = Ticks / 276.0; // ≈ 72
        Assert.That(CountOf(tokens, TaikoToken.DrumRoll), Is.InRange(0.75 * expected, 1.25 * expected));
    }

    [Test]
    public void Drum_roll_starts_are_damped_and_swell_starts_boosted_on_top()
    {
        var weights = TaikoTokens.UnsharpenedWeights(TaikoTokens.Count, 0.2f);

        Assert.That(weights[(int)TaikoToken.DrumRoll], Is.EqualTo(1f / TaikoTokens.DrumRollDamping));
        Assert.That(weights[(int)TaikoToken.LargeDrumRoll], Is.EqualTo(1f / TaikoTokens.DrumRollDamping));
        Assert.That(weights[(int)TaikoToken.None], Is.EqualTo(0.2f));
        Assert.That(weights[(int)TaikoToken.Swell], Is.EqualTo(1f / TaikoTokens.SwellBoost));
        Assert.That(weights[(int)TaikoToken.SwellHold], Is.EqualTo(0.2f), "a swell's hold, like any filler, only has the class weight divided out");
    }

    [Test]
    public void Only_filler_is_down_weighted()
    {
        var weights = TaikoTokens.ClassWeights(TaikoTokens.Count, 0.2f);

        var filler = new[] { TaikoToken.None, TaikoToken.RollHold, TaikoToken.SwellHold };
        Assert.That(filler.Select(t => weights[(int)t]), Is.All.EqualTo(0.2f));
        Assert.That(Enumerable.Range(0, weights.Length).Where(i => !filler.Contains((TaikoToken)i)).Select(i => weights[i]), Is.All.EqualTo(1f));
    }

    [Test]
    public void Flagging_no_token_changes_nothing()
    {
        var model = FixedLogitModel();
        var decoder = model.CreateDecoder(model.StyleVector(0));
        var rows = Rows()[..2_000];

        var plain = decoder.Decode(rows, temperature: 0.8, seed: 7);
        var flaggedNone = decoder.Decode(rows, temperature: 0.8, seed: 7, unsharpened: new bool[model.Vocab]);

        Assert.That(flaggedNone, Is.EqualTo(plain));
    }

    [Test]
    public void A_roll_drawn_unsharpened_is_still_followed_by_its_hold()
    {
        var model = FixedLogitModel();
        var decoder = model.CreateDecoder(model.StyleVector(0));

        var tokens = decoder.Decode(Rows(), temperature: 0.5, seed: 3, TaikoTokens.Transitions(model.Vocab), TaikoTokens.Unsharpened(model.Vocab));

        var starts = Enumerable.Range(0, tokens.Length - 1).Where(t => tokens[t] == (int)TaikoToken.DrumRoll).ToList();
        Assert.That(starts, Is.Not.Empty);
        Assert.That(starts.Select(t => (TaikoToken)tokens[t + 1]), Is.All.EqualTo(TaikoToken.RollHold));
    }

    [Test]
    public void Drum_roll_starts_and_swells_are_unsharpened()
    {
        Assert.That(TaikoTokens.Unsharpened(TaikoTokens.HitsOnly), Is.Null, "a model from before rolls has none");

        var flags = TaikoTokens.Unsharpened(TaikoTokens.Count)!;
        var flagged = Enumerable.Range(0, flags.Length).Where(i => flags[i]).Select(i => (TaikoToken)i);
        Assert.That(flagged, Is.EquivalentTo(new[] { TaikoToken.DrumRoll, TaikoToken.LargeDrumRoll, TaikoToken.Swell, TaikoToken.SwellHold }));
    }
}
