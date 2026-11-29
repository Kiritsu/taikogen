using NUnit.Framework;
using TaikoMapper.Ml.Data;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Data;

public class TaikoDatasetTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp() => _dir = Path.Combine(Path.GetTempPath(), "taikodataset-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public void Windows_read_their_features_from_disk_where_their_tokens_are()
    {
        // 10 ticks × 3 features, each value encoding (tick, feature) so a misplaced read shows.
        const int length = 10, features = 3;
        var rows = Enumerable.Range(0, length).Select(t => Enumerable.Range(0, features).Select(f => t * 10f + f).ToArray()).ToArray();
        var tokens = Enumerable.Range(0, length).Select(t => t % 2 == 0 ? TaikoToken.Don : TaikoToken.None).ToList();
        var example = new TrainingExample("someone", 48, 180, 0, 3.0, ["a", "b", "c"], tokens, rows);
        DatasetWriter.WriteManifest(_dir, [DatasetWriter.Write(example, _dir, "0000_someone")]);

        var dataset = TaikoDataset.Load(_dir, window: 4, stride: 3);

        Assert.That(dataset.Windows, Has.Count.EqualTo(3)); // starts 0, 3, 6 (9 would overrun)
        var second = dataset.Windows[1];
        var buffer = new float[2 + 4 * features];
        second.ReadFeatures(buffer, 2);
        Assert.Multiple(() =>
        {
            Assert.That(buffer[..2], Is.All.EqualTo(0f), "nothing written before the offset");
            Assert.That(buffer[2..], Is.EqualTo(rows[3..7].SelectMany(r => r).ToArray()));
            Assert.That(second.Tokens, Is.EqualTo(tokens[3..7].Select(t => (byte)t).ToArray()));
            Assert.That(dataset.FeatureCount, Is.EqualTo(features));
        });
    }
}
