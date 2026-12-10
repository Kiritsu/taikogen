using NUnit.Framework;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Ml.Runtime.Weights;

namespace TaikoMapper.Ml.Tests.Runtime;

/// <summary>The decoder's per-tick rows: tokens kept off particular ticks, on top of the transition table.</summary>
public class PerTickMaskTests
{
    private const int Features = 3;
    private const int DModel = 4;
    private const int DHidden = 4;
    private const int Ticks = 400;

    /// <summary>A model whose logits ignore its input (zero head weights): only no note, swells and their holds are in reach.</summary>
    private static StyleModelRuntime SwellModel(float swell, float hold)
    {
        var vocab = TaikoTokens.Count;
        var headBias = Enumerable.Repeat(-30f, vocab).ToArray();
        headBias[(int)TaikoToken.None] = 0f;
        headBias[(int)TaikoToken.Swell] = swell;
        headBias[(int)TaikoToken.SwellHold] = hold;

        var weights = new StyleModelWeights(
            Features, DModel, DHidden, 1,
            new float[DModel * Features], new float[DModel], new float[DModel], new float[(vocab + 1) * DModel],
            new float[3 * DHidden * DModel], new float[3 * DHidden * DHidden], new float[3 * DHidden], new float[3 * DHidden],
            new float[vocab * DHidden], headBias);
        return new StyleModelRuntime(weights);
    }

    private static float[][] Rows(int count) => [.. Enumerable.Range(0, count).Select(_ => new float[Features])];

    private static bool[] Forbidding(params TaikoToken[] tokens)
    {
        var row = Enumerable.Repeat(true, TaikoTokens.Count).ToArray();
        foreach (var token in tokens)
            row[(int)token] = false;
        return row;
    }

    private static bool IsSwell(int token) => token is (int)TaikoToken.Swell or (int)TaikoToken.SwellHold;

    [Test]
    public void A_ticks_row_keeps_its_tokens_off_that_tick()
    {
        var model = SwellModel(swell: 2f, hold: 2f);
        var decoder = model.CreateDecoder(model.StyleVector(0));
        var noSwell = Forbidding(TaikoToken.Swell, TaikoToken.SwellHold);
        var rows = Enumerable.Range(0, Ticks).Select(t => t < Ticks / 2 ? noSwell : null).ToArray();
        var transitions = TaikoTokens.Transitions(model.Vocab);

        var sharpened = decoder.Decode(Rows(Ticks), temperature: 1.0, seed: 1, transitions, allowedAt: rows);
        var unsharpened = decoder.Decode(Rows(Ticks), temperature: 0.8, seed: 1, transitions,
            TaikoTokens.Unsharpened(model.Vocab), TaikoTokens.UnsharpenedWeights(model.Vocab, 0.2f), rows);

        Assert.Multiple(() =>
        {
            foreach (var tokens in new[] { sharpened, unsharpened })
            {
                Assert.That(tokens[..(Ticks / 2)].Any(IsSwell), Is.False, "forbidden in the first half");
                Assert.That(tokens[(Ticks / 2)..].Count(t => t == (int)TaikoToken.Swell), Is.GreaterThan(5), "and likely in the second");
            }
        });
    }

    [Test]
    public void A_row_that_would_leave_no_token_is_ignored()
    {
        // A swell is all but certain to start on the first tick, and then only its hold may follow: a row forbidding the
        // hold on the next tick would leave nothing to sample, so it is passed over.
        var model = SwellModel(swell: 10f, hold: 0f);
        var decoder = model.CreateDecoder(model.StyleVector(0));
        bool[]?[] rows = [null, Forbidding(TaikoToken.Swell, TaikoToken.SwellHold), null, null];

        var tokens = decoder.Decode(Rows(4), temperature: 1.0, seed: 2, TaikoTokens.Transitions(model.Vocab), allowedAt: rows);

        Assert.That(tokens[..2], Is.EqualTo(new[] { (int)TaikoToken.Swell, (int)TaikoToken.SwellHold }));
    }

    [Test]
    public void Rows_that_forbid_nothing_change_nothing()
    {
        var model = SwellModel(swell: 2f, hold: 2f);
        var decoder = model.CreateDecoder(model.StyleVector(0));
        var transitions = TaikoTokens.Transitions(model.Vocab);
        var everything = Forbidding();

        var plain = decoder.Decode(Rows(Ticks), temperature: 0.8, seed: 5, transitions);
        var withRows = decoder.Decode(Rows(Ticks), temperature: 0.8, seed: 5, transitions,
            allowedAt: Enumerable.Range(0, Ticks).Select(t => t % 2 == 0 ? null : everything).ToArray());

        Assert.That(withRows, Is.EqualTo(plain));
    }

    [Test]
    public void Rejects_rows_that_do_not_fit()
    {
        var model = SwellModel(swell: 2f, hold: 2f);
        var decoder = model.CreateDecoder(model.StyleVector(0));

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => decoder.Decode(Rows(4), 1.0, 0, allowedAt: new bool[]?[3]), "one row per tick");
            Assert.Throws<ArgumentException>(() => decoder.Decode(Rows(2), 1.0, 0, allowedAt: [null, new bool[3]]), "one flag per token");
        });
    }
}
