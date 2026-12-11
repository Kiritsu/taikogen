using System.IO.Compression;
using NUnit.Framework;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;
using OsuBeatmap = osu.Game.Beatmaps.Beatmap;

namespace TaikoMapper.Beatmap.Tests.Io;

public class MapsetPackagerTests
{
    private static readonly MapsetMetadata Metadata = new("Song: Remix", "Some Artist", "Friend", Source: "Game", Tags: "taiko test");
    private static readonly TimingSegment[] Timing = [new(120.0, 150.0), new(30_000.0, 180.0)];
    private static readonly byte[] Audio = [1, 2, 3, 4];

    private static TaikoChart Chart(params double[] times) =>
        new(Timing, [.. times.Select(t => new NoteEvent(t, TaikoColor.Don))]);

    private static ZipArchive Package(IReadOnlyList<MapsetDifficulty> difficulties)
    {
        var output = new MemoryStream();
        MapsetPackager.Write(output, new MemoryStream(Audio), ".mp3", Metadata, difficulties);
        output.Position = 0;
        return new ZipArchive(output, ZipArchiveMode.Read);
    }

    private static OsuBeatmap Decode(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return BeatmapIo.Decode(stream);
    }

    [Test]
    public void Bundles_the_audio_and_one_osu_per_difficulty()
    {
        using var zip = Package([new("Futsuu", Chart(120, 520)), new("Oni", Chart(120, 320, 520))]);

        using var audio = new MemoryStream();
        using (var stream = zip.GetEntry("audio.mp3")!.Open())
            stream.CopyTo(audio);

        Assert.Multiple(() =>
        {
            Assert.That(zip.Entries.Select(e => e.FullName), Is.EquivalentTo(new[]
            {
                "audio.mp3",
                "Some Artist - Song_ Remix (Friend) [Futsuu].osu", // ':' is not allowed in Windows file names
                "Some Artist - Song_ Remix (Friend) [Oni].osu",
            }));
            Assert.That(audio.ToArray(), Is.EqualTo(Audio));
        });
    }

    [Test]
    public void Each_difficulty_is_written_with_its_own_settings()
    {
        using var zip = Package([new("Futsuu", Chart(120, 520), new DifficultySettings(4.0, 7.0, 1.4)), new("Oni", Chart(120, 320, 520))]);
        var futsuu = Decode(zip.Entries.Single(e => e.Name.EndsWith("[Futsuu].osu", StringComparison.Ordinal)));
        var oni = Decode(zip.Entries.Single(e => e.Name.EndsWith("[Oni].osu", StringComparison.Ordinal)));

        Assert.Multiple(() =>
        {
            Assert.That((futsuu.Difficulty.OverallDifficulty, futsuu.Difficulty.DrainRate), Is.EqualTo((4.0f, 7.0f)));
            Assert.That((oni.Difficulty.OverallDifficulty, oni.Difficulty.DrainRate), Is.EqualTo((5.0f, 5.0f)), "none given: osu!'s defaults");
        });
    }

    [Test]
    public void Every_difficulty_carries_the_metadata_the_audio_and_the_same_timing()
    {
        using var zip = Package([new("Futsuu", Chart(120, 520)), new("Oni", Chart(120, 320, 520))]);
        var maps = zip.Entries.Where(e => e.Name.EndsWith(".osu", StringComparison.Ordinal)).Select(Decode).ToList();

        Assert.That(maps, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            foreach (var map in maps)
            {
                Assert.That(map.Metadata.Title, Is.EqualTo("Song: Remix"));
                Assert.That(map.Metadata.Artist, Is.EqualTo("Some Artist"));
                Assert.That(map.Metadata.Author.Username, Is.EqualTo("Friend"));
                Assert.That(map.Metadata.Source, Is.EqualTo("Game"));
                Assert.That(map.Metadata.Tags, Is.EqualTo("taiko test"));
                Assert.That(map.Metadata.AudioFile, Is.EqualTo("audio.mp3"));
                Assert.That(map.ControlPointInfo.TimingPoints.Select(p => p.Time), Is.EqualTo(new[] { 120.0, 30_000.0 }));
            }

            Assert.That(maps.Select(m => m.BeatmapInfo.DifficultyName), Is.EquivalentTo(new[] { "Futsuu", "Oni" }));
            Assert.That(maps.Single(m => m.BeatmapInfo.DifficultyName == "Oni").HitObjects, Has.Count.EqualTo(3));
        });
    }

    [Test]
    public void Rejects_two_difficulties_with_the_same_name() =>
        Assert.Throws<ArgumentException>(() => Package([new("Oni", Chart(120)), new("oni", Chart(320))]));

    [Test]
    public void Rejects_an_empty_mapset() =>
        Assert.Throws<ArgumentException>(() => Package([]));

    [Test]
    public void File_names_replace_characters_windows_forbids() =>
        Assert.That(MapsetPackager.Sanitize("a/b:c?d*e\"f<g>h|i\\j"), Is.EqualTo("a_b_c_d_e_f_g_h_i_j"));
}
