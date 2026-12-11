using NUnit.Framework;
using TaikoMapper.Agent;

namespace TaikoMapper.Agent.Tests;

public class ReferenceMapsTests
{
    private string _folder = "";

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"taiko-maps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>A small .osu: <paramref name="mode"/> 0 is osu!, 1 osu!taiko, 3 osu!mania.</summary>
    private static string Map(int mode, string hitObjects) => $"""
        osu file format v14

        [General]
        AudioFilename: song.mp3
        Mode: {mode}

        [Metadata]
        Title:Song
        Artist:Band
        Creator:someone
        Version:Oni

        [Difficulty]
        HPDrainRate:5
        CircleSize:5
        OverallDifficulty:5
        ApproachRate:5
        SliderMultiplier:1.4
        SliderTickRate:1

        [TimingPoints]
        250,500,4,1,0,100,1,0
        8250,400,3,1,0,100,1,0

        [HitObjects]
        {hitObjects}
        """;

    [Test]
    public void A_taiko_map_comes_back_with_its_timing_notes_and_rolls()
    {
        var path = Write("taiko.osu", Map(1, """
            256,192,250,1,0,0:0:0:0:
            256,192,750,1,8,0:0:0:0:
            256,192,1250,1,4,0:0:0:0:
            256,192,1750,1,12,0:0:0:0:
            256,192,2250,2,0,L|356:192,1,140
            256,192,4250,12,0,5250,0:0:0:0:
            """));

        var map = ReferenceMaps.Read(path, 3);

        Assert.Multiple(() =>
        {
            Assert.That(map.Problem, Is.Null);
            Assert.That(map.Index, Is.EqualTo(3));
            Assert.That((map.Version, map.Creator, map.Artist, map.Title, map.AudioFile), Is.EqualTo(("Oni", "someone", "Band", "Song", "song.mp3")));
            Assert.That(map.Timing.Select(s => (s.StartMs, s.Bpm, s.BeatsPerMeasure)), Is.EqualTo(new[] { (250.0, 120.0, 4), (8250.0, 150.0, 3) }));
            Assert.That(map.Notes.Select(n => (n.TimeMs, n.Kat, n.Big)), Is.EqualTo(new[] { (250.0, false, false), (750.0, true, false), (1250.0, false, true), (1750.0, true, true) }));
            Assert.That(map.Rolls.Select(r => (r.StartMs, r.Swell)), Is.EqualTo(new[] { (2250.0, false), (4250.0, true) }));
            Assert.That(map.Rolls[1].EndMs, Is.EqualTo(5250.0));
            Assert.That(map.StarRating, Is.GreaterThan(0));
        });
    }

    [TestCase(0)]
    [TestCase(3)]
    public void A_map_for_another_mode_says_so(int mode)
    {
        var path = Write("other.osu", Map(mode, "64,192,250,1,0,0:0:0:0:"));

        var map = ReferenceMaps.Read(path, 0);

        Assert.That(map.Problem, Does.Contain("isn't an osu!taiko map"));
        Assert.That(map.Notes, Is.Empty);
    }

    [Test]
    public void An_unreadable_map_says_so_in_its_place()
    {
        var taiko = Write("taiko.osu", Map(1, "256,192,250,1,0,0:0:0:0:"));
        var garbage = Write("garbage.osu", "not a beatmap at all");

        var maps = ReferenceMaps.Read([garbage, taiko]);

        Assert.Multiple(() =>
        {
            Assert.That(maps.Select(m => m.Index), Is.EqualTo(new[] { 0, 1 }));
            Assert.That(maps[0].Problem, Does.Contain("no notes"));
            Assert.That(maps[1].Problem, Is.Null);
        });
    }
}
