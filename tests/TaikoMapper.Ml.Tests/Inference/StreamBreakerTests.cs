using NUnit.Framework;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Inference;

public class StreamBreakerTests
{
    private const int TicksPerBeat = 48;
    private const int Quarter = TicksPerBeat / 4;
    private const int Half = TicksPerBeat / 2;

    [Test]
    public void A_long_quarter_stream_is_cut_into_bursts_no_longer_than_the_limit()
    {
        var song = Song.Stream(notes: 64, spacing: Quarter);

        var broken = song.Break(QuarterLimit(9));

        var removed = song.NoteTicks().Except(NoteTicks(broken)).ToList();
        var pieces = Pieces(broken, Quarter);
        Assert.Multiple(() =>
        {
            Assert.That(pieces.Max(p => p.Count), Is.LessThanOrEqualTo(9));
            Assert.That(removed, Has.Count.EqualTo(6), "as few cuts as the limit allows: 58 notes in 7 bursts of at most 9");
            Assert.That(removed.Select(t => song.Levels[t]), Is.All.EqualTo(4), "each cut removes one 1/4 note between two kept ones");
            Assert.That(pieces.SkipLast(1).Select(p => song.Levels[p[^1]]), Is.All.LessThanOrEqualTo(3), "bursts end on a beat or half beat");
            Assert.That(pieces.Skip(1).Select(p => song.Levels[p[0]]), Is.All.LessThanOrEqualTo(3), "and start on one");
        });
    }

    [Test]
    public void Cuts_fall_where_the_song_is_quietest()
    {
        var song = Song.Stream(notes: 12, spacing: Quarter, onset: 0.8f);
        song.Onset[7 * Quarter] = 0.1f; // a quiet 1/4 note

        var broken = song.Break(QuarterLimit(9));

        Assert.That(song.NoteTicks().Except(NoteTicks(broken)), Is.EqualTo(new[] { 7 * Quarter }));
    }

    [Test]
    public void Finishers_are_kept_over_small_notes()
    {
        var song = Song.Stream(notes: 12, spacing: Quarter);
        foreach (var tick in new[] { 1, 3, 5, 9 }.Select(i => i * Quarter)) // every 1/4 note a cut could remove but one
            song.Tokens[tick] = TaikoToken.LargeDon;

        var broken = song.Break(QuarterLimit(9));

        Assert.That(song.NoteTicks().Except(NoteTicks(broken)), Is.EqualTo(new[] { 7 * Quarter }));
    }

    [Test]
    public void A_long_half_beat_run_is_cut_into_phrases_that_start_on_the_beat()
    {
        var song = Song.Stream(notes: 30, spacing: Half);

        var broken = song.Break(new StreamLimits(RunLimit.None, new RunLimit(5, 5)));

        var removed = song.NoteTicks().Except(NoteTicks(broken)).ToList();
        var pieces = Pieces(broken, Half);
        Assert.Multiple(() =>
        {
            Assert.That(pieces.Max(p => p.Count), Is.LessThanOrEqualTo(5));
            Assert.That(removed, Has.Count.EqualTo(5));
            Assert.That(removed.Select(t => song.Levels[t]), Is.All.EqualTo(3), "half-beat notes go, leaving a beat of rest");
            Assert.That(pieces.Select(p => song.Levels[p[0]]), Is.All.LessThanOrEqualTo(2), "phrases start on a beat");
        });
    }

    [Test]
    public void A_run_past_the_limit_is_cut_into_bursts_and_one_within_it_is_left_alone()
    {
        var song = Song.Stream(notes: 64, spacing: Quarter);
        song.Tokens[40 * Quarter] = TaikoToken.None; // a 40-note stream, then a 23-note one
        var limits = new StreamLimits(new RunLimit(Longest: 23, Burst: 5), RunLimit.None);

        var pieces = Pieces(song.Break(limits), Quarter);

        Assert.Multiple(() =>
        {
            Assert.That(pieces[^1], Has.Count.EqualTo(23), "within the limit: as the model wrote it");
            Assert.That(pieces.SkipLast(1).Select(p => p.Count), Is.All.InRange(3, 7), "past it: bursts of about five");
        });
    }

    [Test]
    public void Runs_within_the_limit_drum_rolls_and_no_limit_are_left_alone()
    {
        var song = Song.Stream(notes: 20, spacing: Quarter);
        song.Tokens[10 * Quarter] = TaikoToken.DrumRoll; // splits the stream into runs of 10 and 9
        for (var t = 10 * Quarter + 1; t < 11 * Quarter; t++)
            song.Tokens[t] = TaikoToken.RollHold;

        Assert.Multiple(() =>
        {
            Assert.That(song.Break(new StreamLimits(new RunLimit(11, 11), new RunLimit(11, 11))), Is.EqualTo(song.Tokens));
            Assert.That(song.Break(StreamLimits.None), Is.EqualTo(song.Tokens));
            Assert.That(song.Break(QuarterLimit(5))
                .Skip(10 * Quarter).Take(Quarter), Is.EqualTo(song.Tokens.Skip(10 * Quarter).Take(Quarter)), "the roll stays whole");
        });
    }

    [TestCase(1.5, 1, 1, 3, 3)]
    [TestCase(2.0, 1, 1, 5, 5)]
    [TestCase(3.25, 3, 3, 11, 11)]
    [TestCase(4.75, 9, 5, 43, 21)]
    [TestCase(5.25, 13, 5, 67, 27)]
    [TestCase(5.75, 17, 5, 103, 35)]
    [TestCase(7.5, 53, 7, 473, 85)]
    public void Limits_follow_human_maps_of_the_target_rating(double stars, int quarterLongest, int quarterBurst, int halfLongest, int halfBurst) =>
        Assert.That(StreamLimits.For(stars), Is.EqualTo(new StreamLimits(new RunLimit(quarterLongest, quarterBurst), new RunLimit(halfLongest, halfBurst))));

    [Test]
    public void Limits_grow_with_the_target()
    {
        var limits = Enumerable.Range(0, 100).Select(i => StreamLimits.For(i / 10.0)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(limits.Select(l => l.Quarter.Longest), Is.Ordered);
            Assert.That(limits.Select(l => l.Quarter.Burst), Is.Ordered);
            Assert.That(limits.Select(l => l.Half.Longest), Is.Ordered);
            Assert.That(limits.Select(l => l.Half.Burst), Is.Ordered);
            Assert.That(limits.All(l => l.Quarter.Burst <= l.Quarter.Longest && l.Half.Burst <= l.Half.Longest), "a burst fits in a run");
            Assert.That(limits.Select(l => l.Quarter.Longest % 2), Is.All.EqualTo(1), "odd lengths: from a beat or half beat to another");
        });
    }

    /// <summary>1/4 runs of at most <paramref name="longest"/> notes, cut with no preferred burst length.</summary>
    private static StreamLimits QuarterLimit(int longest) => new(new RunLimit(longest, longest), RunLimit.None);

    private static List<int> NoteTicks(TaikoToken[] tokens) =>
        Enumerable.Range(0, tokens.Length).Where(t => TaikoTokens.IsHit(tokens[t])).ToList();

    /// <summary>The runs of hits each at most <paramref name="span"/> ticks after the one before, as tick lists.</summary>
    private static List<List<int>> Pieces(TaikoToken[] tokens, int span)
    {
        var pieces = new List<List<int>>();
        foreach (var tick in NoteTicks(tokens))
        {
            if (pieces.Count == 0 || tick - pieces[^1][^1] > span)
                pieces.Add([]);
            pieces[^1].Add(tick);
        }
        return pieces;
    }

    /// <summary>A 4/4 song on a 48-ticks-per-beat grid.</summary>
    private sealed class Song
    {
        public required TaikoToken[] Tokens { get; init; }
        public required int[] Levels { get; init; }
        public required float[] Onset { get; init; }

        /// <summary><paramref name="notes"/> notes from the first downbeat, <paramref name="spacing"/> ticks apart.</summary>
        public static Song Stream(int notes, int spacing, float onset = 0.5f)
        {
            var length = notes * spacing + TicksPerBeat;
            var tokens = new TaikoToken[length];
            for (var i = 0; i < notes; i++)
                tokens[i * spacing] = i % 3 == 2 ? TaikoToken.Kat : TaikoToken.Don;
            return new Song
            {
                Tokens = tokens,
                Levels = Enumerable.Range(0, length).Select(t => NoteThinner.MetricLevel(t, TicksPerBeat, 4)).ToArray(),
                Onset = Enumerable.Repeat(onset, length).ToArray(),
            };
        }

        public List<int> NoteTicks() => StreamBreakerTests.NoteTicks(Tokens);

        public TaikoToken[] Break(StreamLimits limits) => StreamBreaker.Break(Tokens, TicksPerBeat, Levels, Onset, limits);
    }
}
