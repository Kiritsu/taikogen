using NUnit.Framework;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Inference;

public class NoteThinnerTests
{
    private const int TicksPerBeat = 48;
    private const double BeatMs = 500.0; // 120 BPM

    [TestCase(0, 4, 0)]   // downbeat
    [TestCase(96, 4, 1)]  // half-bar (beat 3 of 4/4)
    [TestCase(48, 4, 2)]  // beat
    [TestCase(96, 3, 2)]  // beat 3 of 3/4 is just a beat — odd bars have no half-bar
    [TestCase(24, 4, 3)]  // 1/2
    [TestCase(12, 4, 4)]  // 1/4
    [TestCase(16, 4, 4)]  // 1/3
    [TestCase(6, 4, 5)]   // 1/8
    [TestCase(8, 4, 5)]   // 1/6
    [TestCase(3, 4, 6)]   // 1/16
    public void Ranks_positions_in_the_bar(int tick, int beatsPerMeasure, int expected) =>
        Assert.That(NoteThinner.MetricLevel(tick, TicksPerBeat, beatsPerMeasure), Is.EqualTo(expected));

    [Test]
    public void A_wide_gap_keeps_a_regular_pattern_on_the_strong_beats()
    {
        var song = HalfBeatStream(bars: 4);

        var thinned = song.Thin(minGapMs: 900); // wider than a beat, narrower than two

        Assert.That(NoteTicks(thinned), Is.EqualTo(Enumerable.Range(0, 8).Select(i => i * 2 * TicksPerBeat)),
            "one note every two beats: downbeats and half-bars");
    }

    [Test]
    public void A_gap_narrower_than_the_spacing_keeps_every_note()
    {
        var song = HalfBeatStream(bars: 2);

        Assert.Multiple(() =>
        {
            Assert.That(song.Thin(minGapMs: 0), Is.EqualTo(song.Tokens));
            Assert.That(song.Thin(minGapMs: 200), Is.EqualTo(song.Tokens)); // notes are 250 ms apart
        });
    }

    [Test]
    public void A_strong_position_wins_over_a_louder_weak_one()
    {
        var song = HalfBeatStream(bars: 1);
        song.Strength[TicksPerBeat / 2] = 10f; // a very loud off-beat right after the downbeat

        var thinned = song.Thin(minGapMs: 400);

        Assert.Multiple(() =>
        {
            Assert.That(thinned[0], Is.Not.EqualTo(TaikoToken.None), "the downbeat stays");
            Assert.That(thinned[TicksPerBeat / 2], Is.EqualTo(TaikoToken.None), "the off-beat is too close to it");
        });
    }

    [Test]
    public void A_note_budget_keeps_the_strongest_notes_first()
    {
        var song = HalfBeatStream(bars: 2);
        song.Strength[3 * TicksPerBeat] = 5f; // beat 4 of the first bar is the loudest beat

        var thinned = song.Thin(minGapMs: 0, maxNotes: 5);

        Assert.That(NoteTicks(thinned), Is.EqualTo(new[] { 0, 2 * TicksPerBeat, 3 * TicksPerBeat, 4 * TicksPerBeat, 6 * TicksPerBeat }),
            "both downbeats, both half-bars, then the loudest remaining beat");
    }

    [Test]
    public void Wider_gaps_never_keep_more_notes()
    {
        var song = HalfBeatStream(bars: 8);
        var counts = new[] { 0.0, 300, 600, 900, 1200, 1500 }.Select(gap => NoteTicks(song.Thin(gap)).Count()).ToArray();

        Assert.That(counts, Is.Ordered.Descending);
    }

    private static IEnumerable<int> NoteTicks(TaikoToken[] tokens) =>
        Enumerable.Range(0, tokens.Length).Where(t => tokens[t] != TaikoToken.None);

    /// <summary>A note on every half-beat in 4/4 at 120 BPM, alternating don/kat.</summary>
    private static Song HalfBeatStream(int bars)
    {
        var length = bars * 4 * TicksPerBeat;
        var tokens = new TaikoToken[length];
        var times = new double[length];
        var levels = new int[length];
        var strength = new float[length];
        for (var t = 0; t < length; t++)
        {
            times[t] = t * BeatMs / TicksPerBeat;
            levels[t] = NoteThinner.MetricLevel(t, TicksPerBeat, 4);
            if (t % (TicksPerBeat / 2) == 0)
            {
                tokens[t] = t / (TicksPerBeat / 2) % 2 == 0 ? TaikoToken.Don : TaikoToken.Kat;
                strength[t] = 1f;
            }
        }
        return new Song(tokens, times, levels, strength);
    }

    private sealed record Song(TaikoToken[] Tokens, double[] Times, int[] Levels, float[] Strength)
    {
        public TaikoToken[] Thin(double minGapMs, int maxNotes = int.MaxValue) =>
            NoteThinner.Thin(Tokens, Times, Levels, Strength, minGapMs, maxNotes);
    }
}
