using NUnit.Framework;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Ml.Runtime.Weights;

namespace TaikoMapper.Ml.Tests.Runtime;

/// <summary>The decoder's report of the model's own probabilities per tick.</summary>
public class ProbabilityOutputTests
{
    private const int Features = 3;
    private const int Width = 4;
    private const int Ticks = 500;

    /// <summary>A model whose logits ignore everything (zero weights): no note twice as likely as a don, nothing else.</summary>
    private static StyleModelRuntime Model()
    {
        var vocab = TaikoTokens.Count;
        var headBias = Enumerable.Repeat(-30f, vocab).ToArray();
        headBias[(int)TaikoToken.None] = MathF.Log(2f);
        headBias[(int)TaikoToken.Don] = 0f;

        var weights = new StyleModelWeights(
            Features, Width, Width, 1,
            new float[Width * Features], new float[Width], new float[Width], new float[(vocab + 1) * Width],
            new float[3 * Width * Width], new float[3 * Width * Width], new float[3 * Width], new float[3 * Width],
            new float[vocab * Width], headBias);
        return new StyleModelRuntime(weights);
    }

    private static float[][] Rows(int count) => [.. Enumerable.Range(0, count).Select(_ => new float[Features])];

    [Test]
    public void Each_tick_reports_the_models_own_odds_and_the_draws_stay_the_same()
    {
        var model = Model();
        var decoder = model.CreateDecoder(model.StyleVector(0));
        var vocab = model.Vocab;
        var probabilities = new float[Ticks * vocab];
        var rest = new float[Ticks];

        var plain = decoder.Decode(Rows(Ticks), 0.5, 4);
        var reported = decoder.Decode(Rows(Ticks), 0.5, 4, restProbability: rest, probabilities: probabilities);

        Assert.Multiple(() =>
        {
            Assert.That(reported, Is.EqualTo(plain));
            Assert.That(probabilities[(int)TaikoToken.None], Is.EqualTo(2f / 3f).Within(1e-5), "before the temperature");
            Assert.That(probabilities[(int)TaikoToken.Don], Is.EqualTo(1f / 3f).Within(1e-5));
            Assert.That(Enumerable.Range(0, Ticks).Select(t => probabilities[t * vocab]), Is.EqualTo(rest));
        });
    }

    [Test]
    public void The_output_must_have_a_row_per_tick() =>
        Assert.Throws<ArgumentException>(() =>
        {
            var model = Model();
            model.CreateDecoder(model.StyleVector(0)).Decode(Rows(4), 1.0, 0, probabilities: new float[3]);
        });
}
