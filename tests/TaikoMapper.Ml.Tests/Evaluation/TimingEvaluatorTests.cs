using NUnit.Framework;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;
using TaikoMapper.Ml.Evaluation;

namespace TaikoMapper.Ml.Tests.Evaluation;

public class TimingEvaluatorTests
{
    private string _folder = null!;
    private string _song = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"taiko-eval-{Guid.NewGuid():N}")).FullName;
        _song = Path.Combine(Path.GetTempPath(), $"taiko-eval-{Guid.NewGuid():N}.wav");
        TestAudio.WriteWav(_song, TestAudio.ClickTrack(bpm: 130, offsetMs: 300, seconds: 12));
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_folder, recursive: true);
        File.Delete(_song);
    }

    [Test]
    public void Reads_osz_archives_in_place()
    {
        // A two-difficulty set timed like the click track (130 BPM from 300 ms), packaged as osu! would get it.
        var chart = new TaikoChart([new TimingSegment(300.0, 130.0)], [new NoteEvent(300, TaikoColor.Don), new NoteEvent(762, TaikoColor.Kat)]);
        MapsetPackager.Write(Path.Combine(_folder, "Band - Song.osz"), _song, new MapsetMetadata("Song", "Band", "Friend"),
            [new MapsetDifficulty("Easy", chart), new MapsetDifficulty("Hard", chart)]);

        var results = new TimingEvaluator().Evaluate(_folder);

        Assert.Multiple(() =>
        {
            Assert.That(results.Select(r => r.Id), Is.EquivalentTo(new[] { "Friend/Easy", "Friend/Hard" }));
            Assert.That(results.Select(r => r.HumanBpm), Has.All.EqualTo(130.0).Within(0.01));
            Assert.That(results.Select(r => r.OffsetPhaseErrorMs), Has.All.LessThanOrEqualTo(20.0));
            Assert.That(Directory.GetFiles(_folder), Has.Length.EqualTo(1), "the archive isn't extracted next to itself");
        });
    }
}
