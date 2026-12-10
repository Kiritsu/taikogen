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
            Assert.That(removed, Is.Not.Empty);
            Assert.That(removed.Select(t => song.Levels[t]), Is.All.EqualTo(4), "each cut removes one 1/4 off-beat note between two kept ones");
            Assert.That(pieces.SkipLast(1).Select(p => song.Levels[p[^1]]), Is.All.LessThanOrEqualTo(3), "bursts end on a beat or half beat");
            Assert.That(pieces.Skip(1).Select(p => song.Levels[p[0]]), Is.All.LessThanOrEqualTo(3), "and start on one");
        });
    }

    [Test]
    public void Bursts_vary_in_length_like_human_ones()
    {
        var song = Song.Stream(notes: 400, spacing: Quarter); // the model expects a rest alike on every 1/4 off-beat

        var lengths = Pieces(song.Break(QuarterLimit(15)), Quarter).Select(p => p.Count).ToList();

        var byLength = lengths.GroupBy(l => l).OrderByDescending(g => g.Count()).ToList();
        var repeats = lengths.Zip(lengths.Skip(1)).Count(p => p.First == p.Second && p.First >= 2);
        Assert.Multiple(() =>
        {
            Assert.That(byLength[0].Key, Is.EqualTo(3), "most human bursts are three notes");
            Assert.That(repeats, Is.LessThan(0.4 * (lengths.Count - 1)), "and seldom twice in a row");
            Assert.That(byLength[0].Count(), Is.LessThan(0.75 * lengths.Count), "but not all of them");
            Assert.That(byLength.Count(g => g.Key >= 5), Is.GreaterThanOrEqualTo(2), "some are 5, 7 or longer");
            Assert.That(lengths.Max(), Is.LessThanOrEqualTo(15));
        });
    }

    [Test]
    public void Cuts_go_where_the_model_expected_a_rest()
    {
        var song = Song.Stream(notes: 64, spacing: Quarter);
        var rests = Enumerable.Range(0, 8).Select(bar => (8 * bar + 1) * Quarter).ToHashSet(); // the "e" of beats 1 and 3
        foreach (var tick in rests)
            song.Rest[tick] = 0.6f;
        var others = song.NoteTicks().Count(t => song.Levels[t] == 4 && !rests.Contains(t));

        int atRests = 0, elsewhere = 0;
        foreach (var seed in Enumerable.Range(0, 20))
        {
            var removed = song.NoteTicks().Except(NoteTicks(song.Break(QuarterLimit(9), seed))).ToList();
            atRests += removed.Count(rests.Contains);
            elsewhere += removed.Count(t => !rests.Contains(t));
        }

        Assert.That((double)atRests / rests.Count, Is.GreaterThan(2.0 * elsewhere / others),
            "an off-beat where the model expected a rest is cut far more often than another");
    }

    [Test]
    public void Finishers_are_kept_over_small_notes()
    {
        var song = Song.Stream(notes: 64, spacing: Quarter);
        foreach (var tick in song.NoteTicks().Where(t => song.Levels[t] == 4 && t / Quarter % 8 != 5))
            song.Tokens[tick] = TaikoToken.LargeDon; // every 1/4 off-beat a cut could remove but one a half bar

        foreach (var seed in Enumerable.Range(0, 10))
        {
            var removed = song.NoteTicks().Except(NoteTicks(song.Break(QuarterLimit(9), seed))).ToList();
            Assert.That(removed.Select(t => song.Tokens[t]), Is.All.Not.EqualTo(TaikoToken.LargeDon), $"seed {seed}");
        }
    }

    [Test]
    public void The_same_seed_cuts_the_same_way_and_another_seed_differently()
    {
        var song = Song.Stream(notes: 200, spacing: Quarter);

        var first = song.Break(QuarterLimit(9), seed: 1);
        var again = song.Break(QuarterLimit(9), seed: 1);
        var other = song.Break(QuarterLimit(9), seed: 2);

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.EqualTo(first));
            Assert.That(other, Is.Not.EqualTo(first));
        });
    }

    [Test]
    public void A_long_half_beat_run_is_cut_into_phrases_that_start_on_the_beat()
    {
        var song = Song.Stream(notes: 30, spacing: Half);

        var broken = song.Break(new StreamLimits(int.MaxValue, new RunLimit(5, 5)));

        var removed = song.NoteTicks().Except(NoteTicks(broken)).ToList();
        var pieces = Pieces(broken, Half);
        Assert.Multiple(() =>
        {
            Assert.That(pieces.Max(p => p.Count), Is.LessThanOrEqualTo(5));
            Assert.That(removed, Has.Count.EqualTo(5), "as few cuts as the limit allows");
            Assert.That(removed.Select(t => song.Levels[t]), Is.All.EqualTo(3), "half-beat notes go, leaving a beat of rest");
            Assert.That(pieces.Select(p => song.Levels[p[0]]), Is.All.LessThanOrEqualTo(2), "phrases start on a beat");
        });
    }

    [Test]
    public void A_half_beat_run_is_cut_where_the_model_expected_a_rest()
    {
        var song = Song.Stream(notes: 12, spacing: Half);
        song.Rest[7 * Half] = 0.5f;

        var broken = song.Break(new StreamLimits(int.MaxValue, new RunLimit(9, 9)));

        Assert.That(song.NoteTicks().Except(NoteTicks(broken)), Is.EqualTo(new[] { 7 * Half }));
    }

    [Test]
    public void A_run_past_the_limit_is_cut_into_bursts_and_one_within_it_is_left_alone()
    {
        var song = Song.Stream(notes: 64, spacing: Quarter);
        song.Tokens[40 * Quarter] = TaikoToken.None; // a 40-note stream, then a 23-note one

        var pieces = Pieces(song.Break(QuarterLimit(23)), Quarter);

        Assert.Multiple(() =>
        {
            Assert.That(pieces[^1], Has.Count.EqualTo(23), "within the limit: as the model wrote it");
            Assert.That(pieces.SkipLast(1).Average(p => p.Count), Is.LessThan(8), "past it: bursts of human length");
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
            Assert.That(song.Break(new StreamLimits(11, new RunLimit(11, 11))), Is.EqualTo(song.Tokens));
            Assert.That(song.Break(StreamLimits.None), Is.EqualTo(song.Tokens));
            Assert.That(song.Break(QuarterLimit(5))
                .Skip(10 * Quarter).Take(Quarter), Is.EqualTo(song.Tokens.Skip(10 * Quarter).Take(Quarter)), "the roll stays whole");
        });
    }

    [TestCase(1.5, 1, 3, 3)]
    [TestCase(2.0, 1, 5, 5)]
    [TestCase(3.25, 3, 11, 11)]
    [TestCase(4.75, 9, 43, 21)]
    [TestCase(5.25, 13, 67, 27)]
    [TestCase(5.75, 17, 103, 35)]
    [TestCase(7.5, 53, 473, 85)]
    public void Limits_follow_human_maps_of_the_target_rating(double stars, int quarter, int halfLongest, int halfBurst) =>
        Assert.That(StreamLimits.For(stars), Is.EqualTo(new StreamLimits(quarter, new RunLimit(halfLongest, halfBurst))));

    [Test]
    public void Limits_grow_with_the_target()
    {
        var limits = Enumerable.Range(0, 100).Select(i => StreamLimits.For(i / 10.0)).ToList();

        Assert.Multiple(() =>
        {
            Assert.That(limits.Select(l => l.Quarter), Is.Ordered);
            Assert.That(limits.Select(l => l.Half.Longest), Is.Ordered);
            Assert.That(limits.Select(l => l.Half.Burst), Is.Ordered);
            Assert.That(limits.All(l => l.Half.Burst <= l.Half.Longest), "a burst fits in a run");
            Assert.That(limits.Select(l => l.Quarter % 2), Is.All.EqualTo(1), "odd lengths: from a beat or half beat to another");
        });
    }

    /// <summary>1/4 runs of at most <paramref name="longest"/> notes, 1/2 runs unlimited.</summary>
    private static StreamLimits QuarterLimit(int longest) => new(longest, RunLimit.None);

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

        /// <summary>Per tick, how likely the model thought a rest was: most on 1/4 off-beats, some on half beats.</summary>
        public required float[] Rest { get; init; }

        /// <summary><paramref name="notes"/> notes from the first downbeat, <paramref name="spacing"/> ticks apart.</summary>
        public static Song Stream(int notes, int spacing)
        {
            var length = notes * spacing + TicksPerBeat;
            var tokens = new TaikoToken[length];
            for (var i = 0; i < notes; i++)
                tokens[i * spacing] = i % 3 == 2 ? TaikoToken.Kat : TaikoToken.Don;
            var levels = Enumerable.Range(0, length).Select(t => NoteThinner.MetricLevel(t, TicksPerBeat, 4)).ToArray();
            return new Song
            {
                Tokens = tokens,
                Levels = levels,
                Rest = levels.Select(l => l >= 4 ? 0.1f : l == 3 ? 0.03f : 0.001f).ToArray(),
            };
        }

        public List<int> NoteTicks() => StreamBreakerTests.NoteTicks(Tokens);

        public TaikoToken[] Break(StreamLimits limits, int seed = 0) =>
            StreamBreaker.Break(Tokens, TicksPerBeat, Levels, Rest, limits, seed);
    }
}
