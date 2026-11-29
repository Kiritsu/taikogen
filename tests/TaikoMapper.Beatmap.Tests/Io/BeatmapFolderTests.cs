using NUnit.Framework;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;

namespace TaikoMapper.Beatmap.Tests.Io;

public class BeatmapFolderTests
{
    private static readonly TaikoChart Chart = new([new TimingSegment(0.0, 150.0)], [new NoteEvent(0, TaikoColor.Don)]);
    private string _folder = null!;

    [SetUp]
    public void SetUp() => _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"taiko-folder-{Guid.NewGuid():N}")).FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_folder, recursive: true);

    [Test]
    public void Reads_osz_archives_and_extracted_sets_one_set_at_a_time()
    {
        // An .osz with two difficulties, and an extracted set (in a sub-folder) with one.
        var song = Path.Combine(_folder, "song.mp3");
        File.WriteAllBytes(song, [1, 2, 3]);
        MapsetPackager.Write(Path.Combine(_folder, "Band - Song.osz"), song, new MapsetMetadata("Song", "Band", "Friend"),
            [new MapsetDifficulty("Easy", Chart), new MapsetDifficulty("Hard", Chart)]);
        var set = Directory.CreateDirectory(Path.Combine(_folder, "extracted")).FullName;
        File.Copy(song, Path.Combine(set, "song.mp3"));
        BeatmapIo.Save(TaikoBeatmapBuilder.Build(Chart, new MapsetMetadata("Other", "Band", "Friend"), "song.mp3", "Oni"), Path.Combine(set, "map.osu"));
        File.Delete(song);

        var sets = BeatmapFolder.FindSets(_folder);
        var visits = new List<(string Set, string[] Maps, byte[] Song, string AudioPath)>();
        foreach (var each in sets)
        {
            BeatmapFolder.ReadSet(each, s => visits.Add((
                Path.GetFileName(each),
                [.. s.Maps.Select(m => m.Beatmap.BeatmapInfo.DifficultyName)],
                File.ReadAllBytes(s.AudioPath),
                s.AudioPath)));
        }

        var archive = visits.Single(v => v.Set == "Band - Song.osz");
        Assert.Multiple(() =>
        {
            Assert.That(sets, Has.Count.EqualTo(2), "the archive and the extracted folder");
            Assert.That(visits, Has.Count.EqualTo(2), "one song per set");
            Assert.That(archive.Maps, Is.EquivalentTo(new[] { "Easy", "Hard" }), "both maps of the archive share its song");
            Assert.That(visits.Single(v => v.Set == "extracted").Maps, Is.EqualTo(new[] { "Oni" }));
            Assert.That(visits.Select(v => v.Song), Has.All.EqualTo(new byte[] { 1, 2, 3 }), "every song is readable while visited");
            Assert.That(File.Exists(archive.AudioPath), Is.False, "the archive's song was only extracted for the visit");
        });
    }

    [Test]
    public void An_unreadable_archive_throws_so_the_caller_can_skip_it()
    {
        var broken = Path.Combine(_folder, "broken.osz");
        File.WriteAllText(broken, "not a zip");

        Assert.Throws<InvalidDataException>(() => BeatmapFolder.ReadSet(broken, _ => { }));
    }
}
