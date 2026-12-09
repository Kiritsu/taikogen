using NUnit.Framework;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Representation;

public class RollTokenTests
{
    private static readonly TimingSegment Segment = new(startMs: 137.0, bpm: 180.0);

    private static double Ms(double beat) => Math.Round(Segment.BeatsToTime(beat));

    private static RollEvent Roll(double fromBeat, double toBeat, RollKind kind = RollKind.DrumRoll, bool strong = false) =>
        new(Ms(fromBeat), Ms(toBeat), kind, strong);

    [Test]
    public void Round_trips_drum_rolls_and_swells_on_the_grid()
    {
        var chart = new TaikoChart(
            [Segment],
            [new NoteEvent(Ms(0), TaikoColor.Don), new NoteEvent(Ms(8), TaikoColor.Kat)],
            [Roll(1, 2.5), Roll(3, 3.25, strong: true), Roll(4, 7.5, RollKind.Swell)]);

        var tokenizer = new MapTokenizer();
        var encoded = tokenizer.Encode(chart, "x");
        var decoded = tokenizer.Decode(encoded);

        Assert.Multiple(() =>
        {
            Assert.That(decoded.Notes, Is.EqualTo(chart.Notes));
            Assert.That(decoded.Rolls, Is.EqualTo(chart.Rolls));
            Assert.That(encoded.NoteCount, Is.EqualTo(2), "holds and roll starts aren't notes");
            Assert.That(encoded.RollCount, Is.EqualTo(3));
        });
    }

    [Test]
    public void Encodes_a_roll_as_its_start_then_one_hold_per_tick_to_its_end()
    {
        var chart = new TaikoChart([Segment], [], [Roll(1, 1.5), Roll(2, 2.25, RollKind.Swell)]);

        var tokens = new MapTokenizer(ticksPerBeat: 4).Encode(chart, "x").Tokens;

        Assert.That(tokens, Is.EqualTo(new[]
        {
            TaikoToken.None, TaikoToken.None, TaikoToken.None, TaikoToken.None,
            TaikoToken.DrumRoll, TaikoToken.RollHold, TaikoToken.RollHold, TaikoToken.None,
            TaikoToken.Swell, TaikoToken.SwellHold,
        }));
    }

    [Test]
    public void Leaves_out_rolls_shorter_than_an_eighth_of_a_beat()
    {
        // The 1-pixel sliders some maps use as gimmicks: a "roll" that is really one tick long.
        var chart = new TaikoChart([Segment], [new NoteEvent(Ms(0), TaikoColor.Don)], [new RollEvent(Ms(1), Ms(1) + 5, RollKind.DrumRoll)]);

        var encoded = new MapTokenizer().Encode(chart, "x");

        Assert.That(encoded.RollCount, Is.Zero);
    }

    [Test]
    public void Cuts_a_roll_short_before_a_note_inside_it()
    {
        var chart = new TaikoChart([Segment], [new NoteEvent(Ms(2), TaikoColor.Don)], [Roll(1, 3)]);

        var tokenizer = new MapTokenizer();
        var decoded = tokenizer.Decode(tokenizer.Encode(chart, "x"));

        Assert.Multiple(() =>
        {
            Assert.That(decoded.Notes, Is.EqualTo(chart.Notes), "the note wins");
            Assert.That(decoded.Rolls, Has.Count.EqualTo(1));
            Assert.That(decoded.Rolls[0].StartMs, Is.EqualTo(Ms(1)));
            Assert.That(decoded.Rolls[0].EndMs, Is.LessThan(Ms(2)).And.GreaterThan(Ms(1.9)));
        });
    }

    [Test]
    public void Ignores_a_roll_start_without_holds_and_holds_without_a_start()
    {
        var tokens = new[] { TaikoToken.Don, TaikoToken.DrumRoll, TaikoToken.None, TaikoToken.RollHold, TaikoToken.Kat };
        var map = new TokenizedMap("x", [Segment], 4, [tokens.Length], tokens);

        var chart = new MapTokenizer(ticksPerBeat: 4).Decode(map);

        Assert.Multiple(() =>
        {
            Assert.That(chart.Notes, Has.Count.EqualTo(2));
            Assert.That(chart.Rolls, Is.Empty);
        });
    }

    [Test]
    public void Transitions_keep_rolls_well_formed()
    {
        const int v = TaikoTokens.Count;
        var allowed = TaikoTokens.Transitions(v)!;
        bool May(int previous, TaikoToken next) => allowed[previous * v + (int)next];
        const int start = v; // the start of the sequence

        Assert.Multiple(() =>
        {
            Assert.That(TaikoTokens.Transitions(TaikoTokens.HitsOnly), Is.Null, "nothing to constrain without rolls");

            Assert.That(May((int)TaikoToken.DrumRoll, TaikoToken.RollHold), Is.True);
            Assert.That(May((int)TaikoToken.LargeDrumRoll, TaikoToken.RollHold), Is.True);
            Assert.That(May((int)TaikoToken.Swell, TaikoToken.SwellHold), Is.True);
            Assert.That(May((int)TaikoToken.DrumRoll, TaikoToken.None), Is.False, "a roll lasts at least one tick");
            Assert.That(May((int)TaikoToken.DrumRoll, TaikoToken.Don), Is.False);
            Assert.That(May((int)TaikoToken.Swell, TaikoToken.RollHold), Is.False);

            Assert.That(May((int)TaikoToken.RollHold, TaikoToken.RollHold), Is.True);
            Assert.That(May((int)TaikoToken.RollHold, TaikoToken.None), Is.True, "a roll may end");
            Assert.That(May((int)TaikoToken.RollHold, TaikoToken.Kat), Is.True);
            Assert.That(May((int)TaikoToken.RollHold, TaikoToken.SwellHold), Is.False);
            Assert.That(May((int)TaikoToken.None, TaikoToken.RollHold), Is.False, "no hold outside a roll");
            Assert.That(May((int)TaikoToken.Don, TaikoToken.SwellHold), Is.False);
            Assert.That(May(start, TaikoToken.RollHold), Is.False);
            Assert.That(May(start, TaikoToken.Swell), Is.True);
        });
    }
}
