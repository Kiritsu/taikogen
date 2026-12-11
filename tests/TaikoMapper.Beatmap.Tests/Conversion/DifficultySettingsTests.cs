using NUnit.Framework;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.Difficulty;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;
using OsuBeatmap = osu.Game.Beatmaps.Beatmap;

namespace TaikoMapper.Beatmap.Tests.Conversion;

/// <summary>A difficulty's OD, HP and slider multiplier: written into the map, and what they do to its star rating.</summary>
public class DifficultySettingsTests
{
    // A dense, coloured chart at 200 BPM whose rhythm keeps changing (1/4, 1/6, 1/8, 1/2 gaps), so every skill of the
    // calculator has work: OD only enters through the rhythm (a uniform stream rates the same at any OD).
    private static TaikoChart Stream()
    {
        double[] gaps = [1 / 4.0, 1 / 4.0, 1 / 2.0, 1 / 6.0, 1 / 6.0, 1 / 6.0, 1 / 8.0, 1 / 8.0, 1 / 4.0, 3 / 4.0, 1 / 8.0, 1 / 4.0];
        var beat = 60000.0 / 200.0;
        var notes = new List<NoteEvent>();
        var time = 1000.0;
        for (var i = 0; i < 360; i++)
        {
            notes.Add(new NoteEvent(time, i % 5 is 1 or 3 ? TaikoColor.Kat : TaikoColor.Don));
            time += gaps[i % gaps.Length] * beat;
        }
        return new TaikoChart([new TimingSegment(1000.0, 200.0)], notes);
    }

    private static OsuBeatmap RoundTrip(OsuBeatmap beatmap) =>
        BeatmapIo.Decode(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(BeatmapIo.Encode(beatmap))));

    [Test]
    public void The_settings_are_written_into_the_map()
    {
        var map = RoundTrip(TaikoBeatmapBuilder.Build(Stream(), settings: new DifficultySettings(6.5, 4.0, 1.6)));

        Assert.Multiple(() =>
        {
            Assert.That(map.Difficulty.OverallDifficulty, Is.EqualTo(6.5f));
            Assert.That(map.Difficulty.DrainRate, Is.EqualTo(4.0f));
            Assert.That(map.Difficulty.SliderMultiplier, Is.EqualTo(1.6).Within(1e-9));
        });
    }

    [Test]
    public void Without_settings_a_map_has_osus_defaults()
    {
        var map = RoundTrip(TaikoBeatmapBuilder.Build(Stream()));

        Assert.Multiple(() =>
        {
            Assert.That(map.Difficulty.OverallDifficulty, Is.EqualTo(5.0f));
            Assert.That(map.Difficulty.DrainRate, Is.EqualTo(5.0f));
            Assert.That(map.Difficulty.SliderMultiplier, Is.EqualTo(1.4).Within(1e-9));
        });
    }

    [Test]
    public void OD_moves_the_star_rating_a_little_and_HP_not_at_all()
    {
        double Stars(double od, double hp) =>
            TaikoDifficulty.StarRating(TaikoBeatmapBuilder.Build(Stream(), settings: new DifficultySettings(od, hp, 1.4)));
        var plain = Stars(5.0, 5.0);

        Assert.Multiple(() =>
        {
            Assert.That(Stars(5.0, 2.0), Is.EqualTo(plain), "HP drain");
            Assert.That(Stars(5.0, 9.0), Is.EqualTo(plain), "HP drain");
            Assert.That(Stars(9.0, 5.0), Is.Not.EqualTo(plain), "OD: the hit windows enter the rating");
            Assert.That(Math.Abs(Stars(9.0, 5.0) - plain), Is.LessThan(0.1 * plain), "but only a little");
        });
    }

    [TestCase(-0.5, 5.0, 1.4)]
    [TestCase(10.5, 5.0, 1.4)]
    [TestCase(5.0, double.NaN, 1.4)]
    [TestCase(5.0, 5.0, 0.3)]
    [TestCase(5.0, 5.0, 3.7)]
    public void Settings_osu_does_not_accept_are_refused(double od, double hp, double sv) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TaikoBeatmapBuilder.Build(Stream(), settings: new DifficultySettings(od, hp, sv)));
}
