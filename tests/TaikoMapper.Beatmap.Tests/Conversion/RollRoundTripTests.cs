using NUnit.Framework;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.Difficulty;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Beatmap.Tests.Conversion;

public class RollRoundTripTests
{
    private static TaikoChart ChartWithRolls(double bpm) => new(
        [new TimingSegment(0.0, bpm)],
        [new NoteEvent(500, TaikoColor.Don), new NoteEvent(7000, TaikoColor.Kat, IsFinisher: true)],
        [
            new RollEvent(1000, 2500, RollKind.DrumRoll),
            new RollEvent(3000, 3500, RollKind.DrumRoll, IsStrong: true),
            new RollEvent(4000, 6000, RollKind.Swell),
        ]);

    [TestCase(120.0)]
    [TestCase(187.0)]
    public void Drum_rolls_and_swells_survive_the_osu_file(double bpm)
    {
        var chart = ChartWithRolls(bpm);

        var text = BeatmapIo.Encode(TaikoBeatmapBuilder.Build(chart, "t", "audio.mp3", "x"));
        var back = TaikoChartExtractor.Extract(BeatmapIo.Decode(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text))));

        Assert.Multiple(() =>
        {
            Assert.That(back.Notes, Is.EqualTo(chart.Notes));
            Assert.That(back.Rolls, Has.Count.EqualTo(3));
            for (var i = 0; i < chart.Rolls.Count; i++)
            {
                Assert.That(back.Rolls[i].Kind, Is.EqualTo(chart.Rolls[i].Kind), $"roll {i}");
                Assert.That(back.Rolls[i].IsStrong, Is.EqualTo(chart.Rolls[i].IsStrong), $"roll {i}");
                Assert.That(back.Rolls[i].StartMs, Is.EqualTo(chart.Rolls[i].StartMs).Within(1.0), $"roll {i}");
                Assert.That(back.Rolls[i].EndMs, Is.EqualTo(chart.Rolls[i].EndMs).Within(1.0), $"roll {i}");
            }
        });
    }

    [Test]
    public void A_chart_with_rolls_gets_an_official_rating()
    {
        var stars = TaikoDifficulty.StarRating(TaikoBeatmapBuilder.Build(ChartWithRolls(150.0)));

        Assert.That(stars, Is.GreaterThan(0).And.LessThan(5));
    }
}
