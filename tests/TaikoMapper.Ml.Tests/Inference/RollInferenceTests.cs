using NUnit.Framework;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Inference;

/// <summary>How the playability guard and the note thinner treat drum rolls and swells.</summary>
public class RollInferenceTests
{
    private const TaikoToken N = TaikoToken.None, D = TaikoToken.Don, K = TaikoToken.Kat;
    private const TaikoToken R = TaikoToken.DrumRoll, H = TaikoToken.RollHold, S = TaikoToken.Swell, SH = TaikoToken.SwellHold;

    private static double[] Times(int count, double stepMs) => [.. Enumerable.Range(0, count).Select(i => i * stepMs)];

    [Test]
    public void The_guard_drops_a_roll_that_starts_too_soon_whole()
    {
        TaikoToken[] tokens = [D, R, H, H, N, N, D];

        var guarded = new PlayabilityGuard(maxNotesPerSecond: 40.0).Apply(tokens, Times(tokens.Length, 10.0));

        Assert.That(guarded, Is.EqualTo(new[] { D, N, N, N, N, N, D }));
    }

    [Test]
    public void The_guard_keeps_a_roll_and_spaces_the_next_note_from_its_end()
    {
        TaikoToken[] tokens = [D, N, N, R, H, H, D, N, N, K];

        var guarded = new PlayabilityGuard(maxNotesPerSecond: 40.0).Apply(tokens, Times(tokens.Length, 10.0));

        Assert.That(guarded, Is.EqualTo(new[] { D, N, N, R, H, H, N, N, N, K }), "the don 10 ms after the roll's end is dropped");
    }

    [Test]
    public void A_roll_ends_a_mono_streak()
    {
        // Three dons, a swell, three dons: with streaks capped at 4, nothing needs flipping.
        TaikoToken[] tokens = [D, D, D, S, SH, D, D, D];

        var guarded = new PlayabilityGuard(maxNotesPerSecond: 10.0, maxMonoStreak: 4).Apply(tokens, Times(tokens.Length, 100.0));

        Assert.That(guarded, Is.EqualTo(tokens));
    }

    [Test]
    public void The_thinner_keeps_rolls_and_clears_notes_around_them()
    {
        // 120 BPM, a tick every eighth of a beat (62.5 ms): notes on every beat, a roll over beat 2.
        var tokens = new TaikoToken[40];
        for (var beat = 0; beat < 5; beat++)
            tokens[beat * 8] = D;
        tokens[16] = R;
        for (var t = 17; t <= 20; t++)
            tokens[t] = H;
        var times = Times(tokens.Length, 62.5);
        var levels = Enumerable.Range(0, tokens.Length).Select(t => t % 8 == 0 ? 2 : 4).ToArray();
        var strength = new float[tokens.Length];

        var thinned = NoteThinner.Thin(tokens, times, levels, strength, minGapMs: 600);

        Assert.Multiple(() =>
        {
            Assert.That(thinned[16..21], Is.EqualTo(tokens[16..21]), "the roll is untouched");
            Assert.That(thinned[0], Is.EqualTo(D));
            Assert.That(thinned[8], Is.EqualTo(N), "too close to the first note");
            Assert.That(thinned[24], Is.EqualTo(N), "250 ms after the roll ends: too close, though far from any note");
            Assert.That(thinned[32], Is.EqualTo(D));
        });
    }
}
