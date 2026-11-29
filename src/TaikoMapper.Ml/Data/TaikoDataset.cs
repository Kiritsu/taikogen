using System.Runtime.InteropServices;
using System.Text.Json;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Data;

/// <summary>
/// One fixed-length training window: target tokens, author id, and where its features [<see cref="Length"/>×F] lie in
/// its map's <c>features.npy</c>. Features stay on disk until a batch needs them, so a corpus larger than RAM trains.
/// </summary>
public sealed class TrainingWindow
{
    public required long AuthorId { get; init; }
    public required int Length { get; init; }
    public required byte[] Tokens { get; init; } // [Length]
    public required int FeatureCount { get; init; }
    public required string FeaturePath { get; init; }
    public required long FeatureOffset { get; init; } // byte offset of the window's first row in FeaturePath

    /// <summary>Reads the window's features, row-major [<see cref="Length"/>, <see cref="FeatureCount"/>], into <paramref name="destination"/> at <paramref name="offset"/>.</summary>
    public void ReadFeatures(float[] destination, int offset)
    {
        var bytes = MemoryMarshal.AsBytes(destination.AsSpan(offset, Length * FeatureCount)); // .npy <f4 is little-endian, like every target
        using var handle = File.OpenHandle(FeaturePath);
        var read = 0;
        while (read < bytes.Length)
        {
            var n = RandomAccess.Read(handle, bytes[read..], FeatureOffset + read);
            if (n == 0)
                throw new EndOfStreamException($"{FeaturePath} ends inside a training window.");
            read += n;
        }
    }
}

/// <summary>
/// Loads a dataset written by <see cref="DatasetWriter"/> and slices each map into fixed-length
/// windows for training (long sequences are chunked; the trailing partial window is dropped).
/// Only the tokens are held in memory; features are read from disk per batch.
/// </summary>
public sealed class TaikoDataset
{
    public int FeatureCount { get; }
    public int TicksPerBeat { get; }
    public int AuthorCount { get; }
    public IReadOnlyDictionary<string, int> Authors { get; }
    public IReadOnlyList<TrainingWindow> Windows { get; }

    private TaikoDataset(int featureCount, int ticksPerBeat, IReadOnlyDictionary<string, int> authors, List<TrainingWindow> windows)
    {
        FeatureCount = featureCount;
        TicksPerBeat = ticksPerBeat;
        Authors = authors;
        AuthorCount = authors.Count;
        Windows = windows;
    }

    public static TaikoDataset Load(string datasetDir, int window = 512, int stride = 384, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(datasetDir);
        if (window <= 0 || stride <= 0) throw new ArgumentOutOfRangeException(nameof(window));

        var authors = JsonSerializer.Deserialize<Dictionary<string, int>>(
            File.ReadAllText(Path.Combine(datasetDir, "authors.json"))) ?? throw new InvalidDataException("authors.json missing/empty.");
        var manifest = JsonSerializer.Deserialize<List<ExampleMeta>>(
            File.ReadAllText(Path.Combine(datasetDir, "manifest.json"))) ?? throw new InvalidDataException("manifest.json missing/empty.");

        var featureCount = 0;
        var ticksPerBeat = manifest.Count > 0 ? manifest[0].TicksPerBeat : MapTokenizer.DefaultTicksPerBeat;
        var windows = new List<TrainingWindow>();
        var logEvery = Math.Max(25, manifest.Count / 20);

        for (var m = 0; m < manifest.Count; m++)
        {
            var meta = manifest[m];
            var dir = Path.Combine(datasetDir, meta.Id);
            var tokens = NpyReader.ReadUInt8(Path.Combine(dir, "tokens.npy"));
            var featurePath = Path.Combine(dir, "features.npy");
            var (rows, cols, dataOffset) = NpyReader.ReadFloat32MatrixShape(featurePath);
            featureCount = cols;
            var author = authors[meta.AuthorId];

            for (var start = 0; start + window <= rows; start += stride)
            {
                windows.Add(new TrainingWindow
                {
                    AuthorId = author,
                    Length = window,
                    Tokens = tokens[start..(start + window)],
                    FeatureCount = cols,
                    FeaturePath = featurePath,
                    FeatureOffset = dataOffset + (long)start * cols * sizeof(float),
                });
            }

            if ((m + 1) % logEvery == 0 || m + 1 == manifest.Count)
                log?.Invoke($"  loaded {m + 1}/{manifest.Count} maps ({windows.Count} windows)");
        }

        if (windows.Count == 0)
            throw new InvalidDataException("Dataset produced no windows (maps shorter than the window?).");

        return new TaikoDataset(featureCount, ticksPerBeat, authors, windows);
    }
}
