using NUnit.Framework;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Inference;

public class BurstFillerTests
{
    private const int Step = 2;    // a quarter beat, in ticks
    private const int Vocab = TaikoTokens.Count;

    private const TaikoToken O = TaikoToken.None;
    private const TaikoToken D = TaikoToken.Don;
    private const TaikoToken K = TaikoToken.Kat;

    /// <summary>Ticks two to a quarter beat: a quarter off-beat is tick 2 of every 4 (beat = 8 ticks, half beat = 4).</summary>
    private static bool[] OffBeats(int ticks) => [.. Enumerable.Range(0, ticks).Select(t => t % 4 == 2)];

    /// <summary>Per tick the model's chance of a rest (<paramref name="rest"/>), the rest split between don and kat.</summary>
    private static float[] Probabilities(float[] rest, Func<int, bool>? katLikelier = null)
    {
        var p = new float[rest.Length * Vocab];
        for (var t = 0; t < rest.Length; t++)
        {
            var kat = katLikelier?.Invoke(t) ?? false;
            p[t * Vocab] = rest[t];
            p[t * Vocab + (int)TaikoToken.Don] = (1 - rest[t]) * (kat ? 0.3f : 0.7f);
            p[t * Vocab + (int)TaikoToken.Kat] = (1 - rest[t]) * (kat ? 0.7f : 0.3f);
        }
        return p;
    }

    [Test]
    public void More_fills_the_off_beats_between_half_beat_notes_where_the_model_found_a_note_likeliest()
    {
        //               0  1  2  3  4  5  6  7  8  9 10 11 12
        TaikoToken[] tokens = [D, O, O, O, K, O, O, O, D, O, O, O, D];
        var rest = new float[13];
        Array.Fill(rest, 0.9f);
        rest[2] = 0.3f;  // between 0 and 4: the model's favourite
        rest[6] = 0.6f;
        rest[10] = 0.8f;

        var half = BurstFiller.Apply(tokens, OffBeats(13), Step, Probabilities(rest, t => t == 6), Vocab, 0.5);
        var all = BurstFiller.Apply(tokens, OffBeats(13), Step, Probabilities(rest, t => t == 6), Vocab, 1.0);

        Assert.Multiple(() =>
        {
            Assert.That(half, Is.EqualTo(new[] { D, O, D, O, K, O, K, O, D, O, O, O, D }), "two of three, best first, with the likelier hit");
            Assert.That(all.Count(TaikoTokens.IsHit), Is.EqualTo(7));
            Assert.That(BurstFiller.Apply(tokens, OffBeats(13), Step, Probabilities(rest), Vocab, 0.0), Is.EqualTo(tokens));
        });
    }

    [Test]
    public void More_leaves_gaps_that_are_not_half_a_beat_between_two_notes()
    {
        // A note on one side only, or something else in the gap, or no gap at all: nothing to fill.
        TaikoToken[] tokens = [D, O, O, O, O, O, O, O, D, O, O, O, TaikoToken.DrumRoll, TaikoToken.RollHold, TaikoToken.RollHold, O, D];
        var rest = new float[tokens.Length];

        Assert.That(BurstFiller.Apply(tokens, OffBeats(tokens.Length), Step, Probabilities(rest), Vocab, 1.0), Is.EqualTo(tokens));
    }

    [Test]
    public void Fewer_removes_the_off_beat_notes_inside_bursts_where_the_model_found_a_rest_likeliest()
    {
        //               0  1  2  3  4  5  6  7  8  9 10
        TaikoToken[] tokens = [D, O, K, O, D, O, D, O, D, O, D];
        var rest = new float[11];
        rest[2] = 0.1f;
        rest[6] = 0.4f;

        var half = BurstFiller.Apply(tokens, OffBeats(11), Step, Probabilities(rest), Vocab, -0.5);

        Assert.That(half, Is.EqualTo(new[] { D, O, K, O, D, O, O, O, D, O, D }), "the likelier rest goes; on-beat notes and the other stay");
    }

    [Test]
    public void Fewer_keeps_finishers()
    {
        TaikoToken[] tokens = [D, O, TaikoToken.LargeDon, O, D];

        Assert.That(BurstFiller.Apply(tokens, OffBeats(5), Step, Probabilities(new float[5]), Vocab, -1.0), Is.EqualTo(tokens));
    }

    [TestCase(1.5)]
    [TestCase(-1.5)]
    [TestCase(double.NaN)]
    public void The_amount_is_between_minus_one_and_one(double amount) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => BurstFiller.Apply([D, O, D], OffBeats(3), Step, Probabilities(new float[3]), Vocab, amount));
}
