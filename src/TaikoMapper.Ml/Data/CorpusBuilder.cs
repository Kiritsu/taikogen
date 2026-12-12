using System.Collections.Concurrent;
using osu.Game.Beatmaps;
using TaikoMapper.Audio.Decoding;
using TaikoMapper.Audio.Grid;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.Difficulty;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Rhythm;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Data;

/// <summary>
/// Turns a <c>(.osu, audio)</c> pair into a <see cref="TrainingExample"/>: parse the map,
/// analyse the audio, tokenize, and extract per-tick features. This is the training corpus.
/// <see cref="BuildDirectory"/> processes a folder <b>in parallel</b> and decodes +
/// analyses each unique audio file only once (a beatmap set's difficulties share one audio,
/// and the FFT/onset analysis is timing-independent), so it's much faster than naive per-diff work.
/// </summary>
public sealed class CorpusBuilder(int ticksPerBeat = MapTokenizer.DefaultTicksPerBeat)
{
    private readonly MapTokenizer _tokenizer = new(ticksPerBeat);       // immutable → shared across threads
    private readonly MapFeatureExtractor _features = new(); // immutable → shared across threads

    /// <summary>The expensive, timing-independent per-song analysis (the onset envelope) shared by a set's difficulties.</summary>
    private sealed record SharedAudio(OnsetEnvelope Envelope);

    /// <summary>
    /// Scans <paramref name="folder"/> recursively — <c>.osz</c> archives, read in place, and folders of <c>.osu</c>
    /// files — and builds an example for every <b>taiko</b> map whose song resolves, writing each to
    /// <paramref name="outputDir"/> plus the dataset manifest + author map. One beatmap set per worker: each song is
    /// decoded and analysed once for all its maps, then dropped, so memory and temporary disk stay small for any
    /// folder size. Non-taiko / unreadable / song-missing / failing maps are skipped.
    /// </summary>
    public IReadOnlyList<ExampleMeta> BuildDirectory(string folder, string outputDir, Action<string>? log = null, int? maxParallelism = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentException.ThrowIfNullOrEmpty(outputDir);

        var sets = BeatmapFolder.FindSets(folder);
        var degree = maxParallelism is > 0 ? maxParallelism.Value : Environment.ProcessorCount;
        log?.Invoke($"found {sets.Count} beatmap sets in {folder}; building with {degree} parallel jobs...");
        Directory.CreateDirectory(outputDir);

        var results = new ConcurrentBag<(int Set, int Map, ExampleMeta Meta)>();
        var completed = 0;
        Parallel.ForEach(sets.Select((set, index) => (Path: set, Index: index)), new ParallelOptions { MaxDegreeOfParallelism = degree }, set =>
        {
            var maps = 0;
            try
            {
                BeatmapFolder.ReadSet(set.Path, song =>
                {
                    SharedAudio shared;
                    try
                    {
                        shared = AnalyzeAudio(song.AudioPath);
                    }
                    catch (Exception ex)
                    {
                        log?.Invoke($"  skip {Path.GetFileName(set.Path)} (song): {ex.GetType().Name}: {ex.Message}");
                        return;
                    }

                    foreach (var map in song.Maps)
                    {
                        var mapIndex = maps++;
                        try
                        {
                            var example = BuildExample(map.Beatmap, shared);
                            var id = $"{set.Index:D5}-{mapIndex:D2}_{Slug(example.AuthorId)}_{Slug(map.Beatmap.BeatmapInfo.DifficultyName)}";
                            results.Add((set.Index, mapIndex, DatasetWriter.Write(example, outputDir, id)));
                        }
                        catch (Exception ex)
                        {
                            // One bad map (e.g. a broken timing point) must not abort the run.
                            log?.Invoke($"  skip {map.Source}: {ex.GetType().Name}: {ex.Message}");
                        }
                    }
                });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                log?.Invoke($"  skip {Path.GetFileName(set.Path)}: {ex.GetType().Name}");
            }

            var done = Interlocked.Increment(ref completed);
            log?.Invoke($"[{done}/{sets.Count}] {Path.GetFileName(set.Path)}: {maps} taiko map(s)");
        });

        var metas = results.OrderBy(r => r.Set).ThenBy(r => r.Map).Select(r => r.Meta).ToList();
        DatasetWriter.WriteManifest(outputDir, metas);
        return metas;
    }

    /// <summary>Builds one example from a single (.osu, audio) pair.</summary>
    public TrainingExample Build(string osuPath, string audioPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(osuPath);
        ArgumentException.ThrowIfNullOrEmpty(audioPath);
        return BuildExample(BeatmapIo.Load(osuPath), AnalyzeAudio(audioPath));
    }

    /// <summary>Decode → onset envelope (FFT). Timing-independent, so it's cached per audio file. Peak-picking
    /// is tempo-aware and therefore done per difficulty in <see cref="BuildExample"/>.</summary>
    private static SharedAudio AnalyzeAudio(string audioPath) => new(Envelope(AudioDecoder.Decode(audioPath)));

    /// <summary>The onset envelope training reads a song's features from (FFT; timing-independent).</summary>
    internal static OnsetEnvelope Envelope(MonoAudio audio) => new SpectralFluxAnalyzer().Analyze(audio);

    private TrainingExample BuildExample(IBeatmap beatmap, SharedAudio shared)
    {
        var encoded = Encode(beatmap, shared.Envelope, _tokenizer, _features);
        var primary = encoded.Chart.Segments[0];
        return new TrainingExample(
            encoded.Map.AuthorId, ticksPerBeat, primary.Bpm, primary.StartMs, encoded.Stars,
            MapFeatureExtractor.FeatureNames, encoded.Map.Tokens, encoded.Features);
    }

    /// <summary>
    /// A map as training sees it: its chart, its official star rating, its tokens on its own timing's grid, and the
    /// features of the song on that grid, conditioned on its star rating. <see cref="Evaluation.MapScorer"/> reads human
    /// maps through the same steps, so what the model is asked about there is what it learned from.
    /// </summary>
    internal static (TaikoChart Chart, double Stars, TokenizedMap Map, float[][] Features) Encode(
        IBeatmap beatmap, OnsetEnvelope envelope, MapTokenizer tokenizer, MapFeatureExtractor features)
    {
        var author = beatmap.Metadata.Author.Username;
        if (string.IsNullOrWhiteSpace(author))
            author = "unknown";

        var chart = TaikoChartExtractor.Extract(beatmap);
        var stars = TaikoDifficulty.StarRating(beatmap);

        // Peak-pick (tempo-aware, so fast bursts survive) and quantize onto this difficulty's grid.
        // Same analysis the generator uses, so training features match inference features.
        var onsets = new OnsetPeakPicker().Pick(envelope, chart.Segments[0].Bpm);
        var grid = new RhythmQuantizer(BeatDivisors.Extended).Quantize(chart.Segments, onsets);
        var tokenized = tokenizer.Encode(chart, author);
        return (chart, stars, tokenized, features.Extract(tokenized.Grid(), grid.Onsets, envelope, stars));
    }

    private static string Slug(string? text)
    {
        var chars = (text ?? string.Empty).Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray();
        var slug = new string(chars).Trim('-');
        return slug.Length == 0 ? "x" : slug;
    }
}
