using NUnit.Framework;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Ml.Runtime.Weights;

namespace TaikoMapper.Ml.Tests.Runtime;

/// <summary>The decoder's scales: a token's rate in the temperature draw, apart from its sharpening.</summary>
public class SharpenedScaleTests
{
    private const int Features = 3;
    private const int Width = 4;
    private const int Ticks = 20000;

    /// <summary>
    /// A model whose logits ignore everything (zero weights): no note, a don and a big don at even odds, and a swell start
    /// at <paramref name="swell"/>.
    /// </summary>
    private static StyleModelRuntime EvenModel(float swell = -30f)
    {
        var vocab = TaikoTokens.Count;
        var headBias = Enumerable.Repeat(-30f, vocab).ToArray();
        headBias[(int)TaikoToken.None] = headBias[(int)TaikoToken.Don] = headBias[(int)TaikoToken.LargeDon] = 0f;
        headBias[(int)TaikoToken.Swell] = swell;

        var weights = new StyleModelWeights(
            Features, Width, Width, 1,
            new float[Width * Features], new float[Width], new float[Width], new float[(vocab + 1) * Width],
            new float[3 * Width * Width], new float[3 * Width * Width], new float[3 * Width], new float[3 * Width],
            new float[vocab * Width], headBias);
        return new StyleModelRuntime(weights);
    }

    private static float[][] Rows(int count) => [.. Enumerable.Range(0, count).Select(_ => new float[Features])];

    private static float[] Scales(float finisher) => TaikoTokens.SharpenedScales(TaikoTokens.Count, finisher) ?? Enumerable.Repeat(1f, TaikoTokens.Count).ToArray();

    private static double Share(int[] tokens, TaikoToken token) => tokens.Count(t => t == (int)token) / (double)tokens.Length;

    [Test]
    public void Scales_of_one_change_nothing()
    {
        var model = EvenModel();
        var decoder = model.CreateDecoder(model.StyleVector(0));

        var plain = decoder.Decode(Rows(2000), temperature: 0.8, seed: 3);
        var ones = decoder.Decode(Rows(2000), temperature: 0.8, seed: 3, scales: Scales(1f));

        Assert.That(ones, Is.EqualTo(plain));
    }

    [TestCase(0.25f)]
    [TestCase(4f)]
    public void A_scale_multiplies_the_tokens_odds_after_the_temperature(float scale)
    {
        var model = EvenModel();
        var decoder = model.CreateDecoder(model.StyleVector(0));

        var tokens = decoder.Decode(Rows(Ticks), temperature: 0.8, seed: 7, scales: Scales(scale));

        // Even logits stay even at any temperature: a big don has odds s against one each for no note and a don.
        Assert.That(Share(tokens, TaikoToken.LargeDon), Is.EqualTo(scale / (2.0 + scale)).Within(0.015));
    }

    [Test]
    public void Scales_leave_the_unsharpened_draw_alone()
    {
        var model = EvenModel(swell: -2f);
        var decoder = model.CreateDecoder(model.StyleVector(0));
        var unsharpened = TaikoTokens.Unsharpened(model.Vocab);
        var weights = TaikoTokens.UnsharpenedWeights(model.Vocab, 0.2f);

        var plain = decoder.Decode(Rows(Ticks), 0.8, 11, unsharpened: unsharpened, weights: weights);
        var scaled = decoder.Decode(Rows(Ticks), 0.8, 11, unsharpened: unsharpened, weights: weights, scales: Scales(0.25f));

        int[] Swells(int[] tokens) => [.. Enumerable.Range(0, tokens.Length).Where(t => tokens[t] == (int)TaikoToken.Swell)];
        Assert.Multiple(() =>
        {
            Assert.That(Swells(plain), Is.Not.Empty);
            Assert.That(Swells(scaled), Is.EqualTo(Swells(plain)), "the swells land on the same ticks");
            Assert.That(Share(scaled, TaikoToken.LargeDon), Is.LessThan(Share(plain, TaikoToken.LargeDon) / 2));
        });
    }

    [Test]
    public void Scales_must_be_one_positive_number_per_token()
    {
        var model = EvenModel();
        var decoder = model.CreateDecoder(model.StyleVector(0));

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => decoder.Decode(Rows(4), 1.0, 0, scales: new float[3]));
            Assert.Throws<ArgumentException>(() => decoder.Decode(Rows(4), 1.0, 0, scales: new float[TaikoTokens.Count]));
        });
    }
}
