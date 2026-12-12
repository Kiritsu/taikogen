using System.Globalization;
using TaikoMapper.Audio.Decoding;
using TaikoMapper.Audio.Grid;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.Difficulty;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Cli.Support;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Rhythm;
using TaikoMapper.Ml.Data;
using TaikoMapper.Ml.Evaluation;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;

namespace TaikoMapper.Cli;

/// <summary>Command dispatch for the console host.</summary>
internal static class App
{
    public static int Run(string[] args)
    {
        if (args.Length == 0)
            return PrintUsageAnd(1);

        var command = args[0];
        var rest = args[1..];

        try
        {
            return command switch
            {
                "analyze" => RunAnalyze(rest),
                "generate" => RunGenerate(rest),
                "difficulty" => RunDifficulty(rest),
                "dataset" => RunDataset(rest),
                "train" => RunTrain(rest),
                "timing-eval" => RunTimingEval(rest),
                "-h" or "--help" or "help" => PrintUsageAnd(0),
                _ => UnknownCommand(command),
            };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or NotSupportedException or ArgumentException or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    // ---- analyze --------------------------------------------------------------

    private static int RunAnalyze(string[] args)
    {
        var parsed = new ArgParser(args, ValueOptions("--bpm", "--offset", "--export"));
        var path = parsed.FirstPositional();
        if (path is null)
            return Error("analyze requires an audio file path.");

        var bpm = parsed.GetDouble("--bpm");
        var offset = parsed.GetDouble("--offset");
        var dump = parsed.GetFlag("--dump");
        var dumpGrid = parsed.GetFlag("--dump-grid");
        var exportPath = parsed.GetString("--export");

        var audio = AudioDecoder.Decode(path);
        var analysis = new RhythmAnalyzer().Analyze(audio, bpm, offset);
        var segment = analysis.Segment;

        Console.WriteLine($"Analyzing: {path}");
        Console.WriteLine($"  duration    : {audio.DurationSeconds:F2} s");
        Console.WriteLine($"  sample rate : {audio.SampleRate} Hz");
        Console.WriteLine($"  BPM         : {segment.Bpm:F2}  ({Source(analysis.BpmOverridden, analysis.Confidence)})");
        Console.WriteLine($"  offset      : {segment.StartMs:F0} ms  ({(analysis.OffsetOverridden ? "manual" : "detected")})");
        Console.WriteLine($"  beat length : {segment.BeatLengthMs:F2} ms  ({segment.BeatsPerMeasure}/4)");

        if (analysis.Segments.Count > 1)
        {
            Console.WriteLine($"  timing pts  : {analysis.Segments.Count} (auto re-anchored for drift)");
            for (var i = 0; i < analysis.Segments.Count; i++)
                Console.WriteLine($"    [{i}] {analysis.Segments[i].StartMs,8:F0} ms  {analysis.Segments[i].Bpm:F2} BPM");
        }

        if (dump)
            DumpDetail(analysis);

        if (dumpGrid || exportPath is not null)
        {
            var grid = new GridAnalyzer().Build(analysis);
            if (dumpGrid)
                DumpGrid(grid);
            if (exportPath is not null)
            {
                GridExport.Write(exportPath, path, analysis, grid);
                Console.WriteLine($"  exported    : {exportPath}");
            }
        }

        return 0;
    }

    // ---- generate -------------------------------------------------------------

    private static int RunGenerate(string[] args)
    {
        var parsed = new ArgParser(args, ValueOptions(
            "--difficulty", "--seed", "--out", "--bpm", "--offset", "--model", "--author", "--temp", "--dynamics", "--bursts",
            "--title", "--artist", "--creator", "--source", "--tags"));
        var path = parsed.FirstPositional();
        if (path is null)
            return Error("generate requires an audio file path.");

        var spec = parsed.GetString("--difficulty");
        if (spec is null)
            return Error("generate requires --difficulty <stars> — or several: --difficulty \"Futsuu=2.5,Oni=4.8,6\".");

        var modelPath = parsed.GetString("--model");
        if (modelPath is null)
            return Error("generate requires --model <model.dat> (train one with `train`). Omit --author for a generic style.");

        var difficulties = DifficultyList.Parse(spec);
        var title = parsed.GetString("--title");
        var metadata = new MapsetMetadata(
            title ?? Path.GetFileNameWithoutExtension(path),
            parsed.GetString("--artist") ?? "Unknown Artist",
            parsed.GetString("--creator") ?? "TaikoMapper",
            parsed.GetString("--source") ?? string.Empty,
            parsed.GetString("--tags") ?? string.Empty);
        var dynamics = parsed.GetDouble("--dynamics") ?? new GenerationOptions().Dynamics;
        if (!double.IsFinite(dynamics) || dynamics is < 0 or > 2)
            return Error("--dynamics must be between 0 (off) and 2.");
        var bursts = parsed.GetDouble("--bursts") ?? 0.0;
        if (!double.IsFinite(bursts) || bursts is < -1 or > 1)
            return Error("--bursts must be between -1 (fewer) and 1 (more); 0 is as the model.");
        var options = new GenerationOptions(
            parsed.GetDouble("--bpm"),
            parsed.GetDouble("--offset"),
            parsed.GetDouble("--temp") ?? 0.8,
            parsed.GetInt("--seed") ?? 0,
            Dynamics: dynamics,
            Bursts: bursts);

        var outPath = parsed.GetString("--out") ?? MapsetPackager.Sanitize(
            title is null ? Path.GetFileNameWithoutExtension(path) + ".osz" : $"{metadata.Artist} - {metadata.Title}.osz");
        if (!outPath.EndsWith(".osz", StringComparison.OrdinalIgnoreCase) && difficulties.Count > 1)
            return Error("a bare .osu holds one difficulty — write several to a .osz.");

        return GenerateWithModel(path, modelPath, parsed.GetString("--author"), difficulties, metadata, options, outPath);
    }

    // ---- dataset (build / inspect a training corpus) --------------------------

    private static int RunDataset(string[] args)
    {
        if (args.Length > 0 && args[0] == "stats")
            return RunDatasetStats(args[1..]);
        if (args.Length == 0 || args[0] != "build")
            return Error("usage: dataset build <folder> --out <dir> [--ticks <n>] [--jobs <n>]  |  dataset stats <dir>");

        var parsed = new ArgParser(args[1..], ValueOptions("--out", "--ticks", "--jobs"));
        var folder = parsed.FirstPositional();
        if (folder is null)
            return Error("dataset build requires a folder of taiko maps + audio.");
        if (!Directory.Exists(folder))
            return Error($"folder not found: {folder}");

        var outDir = parsed.GetString("--out") ?? "dataset";
        var ticks = parsed.GetInt("--ticks") ?? MapTokenizer.DefaultTicksPerBeat;
        var jobs = parsed.GetInt("--jobs");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var metas = new CorpusBuilder(ticks)
            .BuildDirectory(folder, outDir, line => Console.WriteLine("  " + line), jobs);

        Console.WriteLine($"dataset: {metas.Count} examples → {outDir}  ({stopwatch.Elapsed.TotalSeconds:F1}s, {jobs?.ToString() ?? "all"} jobs)");
        return 0;
    }

    private static int RunDatasetStats(string[] args)
    {
        var parsed = new ArgParser(args, ValueOptions("--min-maps"));
        var dir = parsed.FirstPositional();
        if (dir is null)
            return Error("usage: dataset stats <dir> [--min-maps <n>]");
        if (!Directory.Exists(dir))
            return Error($"folder not found: {dir}");

        var minMaps = parsed.GetInt("--min-maps") ?? 8; // below this, per-author style is hard to learn
        var stats = DatasetStats.Compute(DatasetStats.ReadManifest(dir));

        Console.WriteLine($"dataset stats: {dir}");
        Console.WriteLine($"  examples : {stats.TotalExamples}   authors : {stats.TotalAuthors}");

        Console.WriteLine("  difficulty histogram (by ★):");
        foreach (var (star, count) in stats.StarHistogram)
            Console.WriteLine($"    {star,2}★ : {new string('#', Math.Min(count, 50))} {count}");

        Console.WriteLine($"  per-author (authors with < {minMaps} maps are flagged — thin for style learning):");
        foreach (var a in stats.Authors)
        {
            var flag = a.Count < minMaps ? "  ⚠ thin" : string.Empty;
            Console.WriteLine($"    {a.Author,-24} {a.Count,3} maps  ★{a.MinStars:F1}–{a.MaxStars:F1} (mean {a.MeanStars:F1}){flag}");
        }

        var thin = stats.Authors.Count(a => a.Count < minMaps);
        Console.WriteLine($"  {thin}/{stats.TotalAuthors} authors are thin (< {minMaps} maps).");
        return 0;
    }

    // ---- timing-eval (score the detector vs corpus ground truth) --------------

    private static int RunTimingEval(string[] args)
    {
        var parsed = new ArgParser(args, ValueOptions("--jobs", "--sample"));
        var folder = parsed.FirstPositional();
        if (folder is null)
            return Error("timing-eval requires a folder of taiko maps + audio.");
        if (!Directory.Exists(folder))
            return Error($"folder not found: {folder}");

        var results = new TimingEvaluator()
            .Evaluate(folder, line => Console.WriteLine("  " + line), parsed.GetInt("--jobs"), parsed.GetInt("--sample"));
        if (results.Count == 0)
            return Error("no taiko maps with audio found.");

        var offsetErrors = results.Select(r => r.OffsetPhaseErrorMs).OrderBy(x => x).ToArray();
        var segments = results.Select(r => r.DetectedSegments).OrderBy(x => x).ToArray();
        var offBeat = results.Count(r => r.OffsetPhaseErrorMs > 60_000.0 / r.HumanBpm * 3 / 8); // locked near half a beat

        Console.WriteLine($"timing-eval: {results.Count} maps");
        Console.WriteLine($"  offset phase error : median {offsetErrors[offsetErrors.Length / 2]:F0} ms  mean {offsetErrors.Average():F0} ms  (<=20 ms: {results.Count(r => r.OffsetPhaseErrorMs <= 20)}/{results.Count}; ~half a beat off: {offBeat})");
        foreach (var format in results.GroupBy(r => r.AudioFormat).OrderByDescending(g => g.Count()))
        {
            var signed = format.Where(r => r.OffsetPhaseErrorMs <= 60).Select(r => r.SignedOffsetErrorMs).OrderBy(x => x).ToArray();
            if (signed.Length > 0)
                Console.WriteLine($"    {format.Key,-5} {format.Count(),6} maps: signed error (|err| <= 60 ms) median {signed[signed.Length / 2]:+0;-0;0} ms  (+ = our grid late)");
        }
        Console.WriteLine($"  detected segments  : median {segments[segments.Length / 2]}  (==1: {results.Count(r => r.DetectedSegments == 1)}/{results.Count}; human ==1: {results.Count(r => r.HumanTimingPoints == 1)}/{results.Count})");
        Console.WriteLine($"  BPM (octave-aware) : {results.Count(r => OctaveClose(r.DetectedBpm, r.HumanBpm))}/{results.Count} within 2 BPM");
        Console.WriteLine($"  BPM exact          : same {results.Count(r => Math.Abs(r.DetectedBpm - r.HumanBpm) <= 2)}  doubled {results.Count(r => Math.Abs(r.DetectedBpm - 2 * r.HumanBpm) <= 2)}  halved {results.Count(r => Math.Abs(r.DetectedBpm - r.HumanBpm / 2) <= 2)}  (of {results.Count})");

        // The fully automatic path generation uses: refined BPM, offset at that BPM, tempo-change splits.
        var autoTimed = results.Where(r => !double.IsNaN(r.AutoOffsetErrorMs)).ToList();
        var single = results.Where(r => r.HumanTimingPoints == 1).ToList();
        var multi = results.Where(r => r.HumanTimingPoints > 1).ToList();
        Console.WriteLine("  automatic (as generation runs it):");
        Console.WriteLine($"    BPM within 0.1 of the map's: {results.Count(r => Math.Abs(r.AutoBpm - r.HumanBpm) <= 0.1)}  within 0.5: {results.Count(r => Math.Abs(r.AutoBpm - r.HumanBpm) <= 0.5)}  octave-aware within 2: {results.Count(r => OctaveClose(r.AutoBpm, r.HumanBpm))}  (of {results.Count})");
        Console.WriteLine($"    offset <= 20 ms: {autoTimed.Count(r => r.AutoOffsetErrorMs <= 20)}/{autoTimed.Count} maps where its BPM is the map's or half");
        Console.WriteLine($"    one-timing-point maps split anyway: {single.Count(r => r.AutoSegments > 1)}/{single.Count};  multi-point maps given one: {multi.Count(r => r.AutoSegments == 1)}/{multi.Count}");
        Console.WriteLine($"    map's beats on our grid (±20 ms, whole song): mean {results.Average(r => r.AutoBeatAgreement):P1};  maps with >= 90%: {results.Count(r => r.AutoBeatAgreement >= 0.9)}/{results.Count}");
        return 0;
    }

    private static bool OctaveClose(double a, double b)
    {
        foreach (var f in new[] { 1.0, 2.0, 0.5, 3.0, 1.0 / 3.0 })
            if (Math.Abs(a * f - b) <= 2.0)
                return true;
        return false;
    }

    // ---- train ----------------------------------------------------------------

    private static int RunTrain(string[] args)
    {
        var parsed = new ArgParser(args, ValueOptions("--out", "--epochs", "--window", "--stride", "--seed", "--batch", "--device"));
        var dir = parsed.FirstPositional();
        if (dir is null)
            return Error("train requires a dataset directory (from `dataset build`).");
        if (!Directory.Exists(dir))
            return Error($"dataset not found: {dir}");

        var device = TorchDevice.Resolve(parsed.GetString("--device"), out var deviceLabel);
        var outPath = parsed.GetString("--out") ?? "model.dat";
        var window = parsed.GetInt("--window") ?? 512;
        var stride = parsed.GetInt("--stride") ?? 384;
        var options = new StyleTrainer.Options(
            Epochs: parsed.GetInt("--epochs") ?? 20,
            BatchSize: parsed.GetInt("--batch") ?? 8,
            Seed: parsed.GetInt("--seed") ?? 0);

        Console.WriteLine($"loading dataset from {dir} ...");
        var dataset = TaikoDataset.Load(dir, window, stride, Console.WriteLine);
        Console.WriteLine($"dataset: {dataset.Windows.Count} windows · {dataset.AuthorCount} authors · {dataset.FeatureCount} features");
        if (!dataset.Windows.Any(w => w.Tokens.Any(t => TaikoTokens.IsRollStart((TaikoToken)t))))
            Console.WriteLine("note: the dataset has no drum rolls or swells (built before they were supported?) — rebuild it with `dataset` for a model that places them.");

        const int dModel = 128, dHidden = 128, layers = 1;
        var model = new TaikoStyleModel(dataset.FeatureCount, dataset.AuthorCount, dModel, dHidden, layers, TaikoTokens.Count);
        var config = new ModelConfig(
            dataset.FeatureCount, dataset.TicksPerBeat, dModel, dHidden, layers,
            new Dictionary<string, int>(dataset.Authors), MapFeatureExtractor.FeatureNames)
        {
            Vocab = TaikoTokens.Count,
            FillerWeight = StyleTrainer.FillerWeight(dataset),
        };

        Console.WriteLine($"training: {options.Epochs} epochs · batch {options.BatchSize} · {dataset.Windows.Count / options.BatchSize + 1} batches/epoch · device {deviceLabel} · checkpoints → {outPath} ...");

        // The file always holds the best epoch so far (lowest loss): a worse one, as when training goes unstable late in
        // a run, never overwrites it.
        StyleTrainer.EpochResult? best = null;
        new StyleTrainer().Train(model, dataset, options, Console.WriteLine, onEpochEnd: result =>
        {
            if (best is not null && result.Loss >= best.Loss)
            {
                Console.WriteLine($"  epoch {result.Epoch} is worse than epoch {best.Epoch} (loss {best.Loss:F4}): {outPath} keeps epoch {best.Epoch}");
                return;
            }
            best = result;
            StyleModelIo.Save(model, config, outPath);
            Console.WriteLine($"  checkpoint saved → {outPath} (epoch {result.Epoch}) — safe to stop");
        }, device: device);

        Console.WriteLine(best is null
            ? "no epochs ran: nothing saved"
            : $"saved model → {outPath} (+ {outPath}.json): epoch {best.Epoch}, loss {best.Loss:F4}, placed-acc {best.PlacedAccuracy:P1}");
        return 0;
    }

    private static int GenerateWithModel(
        string audioPath, string modelPath, string? authorName, IReadOnlyList<DifficultyRequest> difficulties,
        MapsetMetadata metadata, GenerationOptions options, string outPath)
    {
        if (!File.Exists(modelPath))
            return Error($"model not found: {modelPath}");

        // The model runs in plain C# — TorchSharp (and its native libtorch) is never loaded here.
        var config = StyleModelIo.LoadConfig(modelPath);
        var model = StyleModelRuntime.Load(modelPath);

        // --author is optional: omitting it generates in a generic, author-agnostic style
        // (the centroid of every learned author).
        var authorId = -1;
        if (authorName is not null && !config.Authors.TryGetValue(authorName, out authorId))
            return Error($"unknown author '{authorName}'. Trained authors: {string.Join(", ", config.Authors.Keys)}");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var results = new StyleGenerator().GenerateMapset(audioPath, model, config, authorId, difficulties, options, ReportProgress);

        if (outPath.EndsWith(".osz", StringComparison.OrdinalIgnoreCase))
            MapsetPackager.Write(outPath, audioPath, metadata, [.. results.Select(r => new MapsetDifficulty(r.Name, r.Chart, r.Settings))]);
        else
            BeatmapIo.Save(TaikoBeatmapBuilder.Build(results[0].Chart, metadata, Path.GetFileName(audioPath), results[0].Name, results[0].Settings), outPath);

        Console.WriteLine($"Generated: {outPath}  ({results.Count} difficult{(results.Count == 1 ? "y" : "ies")}, {clock.Elapsed.TotalSeconds:F1} s)");
        Console.WriteLine($"  {metadata.Artist} - {metadata.Title} (by {metadata.Creator}) · style {authorName ?? "generic (all authors averaged)"} · temp {options.Temperature:F2} · dynamics {options.Dynamics:F2} · bursts {options.Bursts:+0.##;-0.##;0} · seed {options.Seed}");
        foreach (var r in results)
        {
            var thinned = !r.IsThinned
                ? string.Empty
                : "  thinned: " + string.Join(", ", new[]
                {
                    r.MinGapMs > 0 ? $"notes ≥{r.MinGapMs:F0} ms apart" : null,
                    r.MaxNotes is { } budget ? $"strongest {budget} kept" : null,
                }.Where(part => part is not null));
            var settings = r.Settings is { } s ? FormattableString.Invariant($"  OD {s.OverallDifficulty:0.#} HP {s.DrainRate:0.#}") : string.Empty;
            Console.WriteLine($"  {r.Name,-14} target {r.TargetStars,5:F2}★  achieved {r.StarRating,5:F2}★  {r.Chart.NoteCount,5} notes ({r.Chart.NotesPerSecond:F1}/s)  {ColorBreakdown(r.Chart)}{settings}{thinned}");
        }
        return 0;
    }

    private static void ReportProgress(GenerationProgress progress)
    {
        if (progress.Stage == GenerationStage.Analyzing)
            Console.WriteLine("  analyzing the audio…");
        else if (progress.Stage == GenerationStage.Attempt)
            Console.WriteLine($"  [{progress.DifficultyIndex + 1}/{progress.DifficultyCount}] {progress.DifficultyName}: try {progress.Attempt} → {progress.StarRating:F2}★");
    }

    // ---- difficulty -----------------------------------------------------------

    private static int RunDifficulty(string[] args)
    {
        var parsed = new ArgParser(args, ValueOptions());
        var path = parsed.FirstPositional();
        if (path is null)
            return Error("difficulty requires a .osu file path.");

        var stars = TaikoDifficulty.StarRating(path);
        Console.WriteLine($"{stars:F2}★  {path}");
        return 0;
    }

    // ---- shared ---------------------------------------------------------------

    private static IReadOnlySet<string> ValueOptions(params string[] names) => new HashSet<string>(names, StringComparer.Ordinal);

    private static string ColorBreakdown(TaikoChart chart)
    {
        var don = chart.Notes.Count(n => n.Color == TaikoColor.Don);
        var kat = chart.Notes.Count(n => n.Color == TaikoColor.Kat);
        var finishers = chart.Notes.Count(n => n.IsFinisher);
        var drumRolls = chart.Rolls.Count(r => r.Kind == RollKind.DrumRoll);
        var swells = chart.Rolls.Count(r => r.Kind == RollKind.Swell);
        return $"({don} don, {kat} kat, {finishers} finishers, {drumRolls} drum rolls, {swells} swells)";
    }

    private static void DumpGrid(RhythmGrid grid)
    {
        Console.WriteLine($"  rhythm grid : {grid.Onsets.Count} onsets, {grid.OnTickFraction:P0} on a tick");
        Console.WriteLine($"  divisors    : {string.Join(", ", grid.SupportedDivisors.Select(Fraction))}");

        Console.WriteLine("  onsets per divisor:");
        foreach (var divisor in grid.SupportedDivisors)
        {
            var count = grid.Onsets.Count(o => o.Divisor == divisor);
            if (count > 0)
                Console.WriteLine($"    {Fraction(divisor),-4}: {count}");
        }

        var show = Math.Min(16, grid.Onsets.Count);
        if (show == 0)
            return;

        Console.WriteLine($"  first {show} onsets (raw time -> snapped tick):");
        for (var i = 0; i < show; i++)
        {
            var o = grid.Onsets[i];
            var residual = o.ResidualMs >= 0 ? $"+{o.ResidualMs:F0}" : o.ResidualMs.ToString("F0", CultureInfo.InvariantCulture);
            var tick = o.OnTick ? "on " : "off";
            Console.WriteLine(
                $"    {o.Onset.TimeMs,8:F0} ms  s={o.Onset.Strength:F2}  -> {o.SnappedMs,8:F0} ms  {Fraction(o.Divisor),-4} {tick} ({residual} ms)");
        }
    }

    private static void DumpDetail(RhythmAnalysis analysis)
    {
        var odf = analysis.Onsets;

        Console.WriteLine("  tempo candidates:");
        foreach (var c in analysis.Candidates)
            Console.WriteLine($"    {c.Bpm,7:F2} BPM   strength {c.Strength:F3}");

        double mean = 0, max = 0;
        foreach (var v in odf.Flux)
        {
            mean += v;
            if (v > max) max = v;
        }
        mean = odf.Count > 0 ? mean / odf.Count : 0;

        Console.WriteLine($"  onset envelope: {odf.Count} frames @ {odf.FrameRate:F2} fps, mean {mean:F4}, max {max:F4}");

        var strongest = StrongestFrames(odf.Flux, count: 12);
        Array.Sort(strongest);
        var times = string.Join(", ", strongest.Select(f => $"{odf.FrameToMs(f):F0}"));
        Console.WriteLine($"  strongest onsets (ms): {times}");
    }

    private static string Fraction(BeatDivisor divisor) => $"1/{(int)divisor}";

    private static string Source(bool overridden, double confidence) =>
        overridden ? "manual" : $"detected, confidence {confidence:F2}";

    private static int[] StrongestFrames(double[] flux, int count) =>
        Enumerable.Range(0, flux.Length)
            .OrderByDescending(i => flux[i])
            .Take(Math.Min(count, flux.Length))
            .ToArray();

    private static int Error(string message)
    {
        Console.Error.WriteLine($"error: {message}");
        return 1;
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"error: unknown command '{command}'.");
        PrintUsage();
        return 1;
    }

    private static int PrintUsageAnd(int code)
    {
        PrintUsage();
        return code;
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            """
            taikomapper — osu!taiko auto-mapper (ML)

            Generation is model-based: train a model on a corpus, then generate in an author's
            (or generic) style. Run `dataset build` → `train` → `generate --model`.

            Audio / timing:
              analyze <audio> [--bpm <v>] [--offset <ms>] [--dump] [--dump-grid] [--export <file.json>]
                  Decode audio and report detected BPM / offset / timing.
                  Timing is automatic: the offset is detected and re-anchored when the grid
                  drifts, and tempo changes split into multiple timing points. --bpm / --offset
                  override detection (--offset pins a single timing point); --dump prints tempo
                  candidates and an onset-envelope summary; --dump-grid prints the quantized
                  rhythm grid; --export writes the grid to JSON.

              timing-eval <folder> [--jobs <n>] [--sample <n>]
                  Score automatic timing against a folder of maps' human timing points:
                  offset-phase error, detected vs map BPM, detected vs human segment counts.
                  The folder can hold .osz files (read in place) and/or extracted sets.

              difficulty <map.osu>
                  Print the official osu!taiko star rating for a beatmap.

            ML author-style model:
              dataset build <folder> --out <dir> [--ticks <n>] [--jobs <n>]
                  Build a training corpus from a folder of taiko beatmaps (.osz files, read in
                  place, and/or extracted sets with their audio):
                  tokens + per-tick features (incl. spectral bands) + metadata per map. Runs in
                  parallel (--jobs, default = CPU cores) and caches each song's audio analysis.

              dataset stats <dir> [--min-maps <n>]
                  Summarise a built dataset: per-author map counts + difficulty coverage and a
                  star histogram; flags authors with too few maps for style learning.

              train <dataset-dir> --out <model.dat> [--epochs N] [--window W] [--stride S] [--batch B] [--seed N]
                    [--device auto|cpu|cuda]
                  Train the author-style model on a built dataset (TorchSharp). Writes
                  <model.dat> + <model.dat>.json (author map + config). --device cuda needs a
                  CUDA build (-p:TorchBackend=cuda).

              generate <audio> --model <model.dat> --difficulty <list> [--author <name>] [--temp <t>]
                       [--dynamics <k>] [--bursts <b>] [--seed N] [--out set.osz] [--bpm <v>] [--offset <ms>]
                       [--title <t>] [--artist <a>] [--creator <c>] [--source <s>] [--tags <t>]
                  Generate a mapset from audio with a trained model: one difficulty per entry of
                  --difficulty — a star rating ("5.2") or a list ("Futsuu=2.5,Oni=4.8,6");
                  unnamed entries get the usual taiko name for their stars. The audio is analysed
                  once, so every difficulty shares the same timing; each one is searched until its
                  official star rating matches, and playability guards apply. Omit --author for a
                  generic style (the average of all learned authors). Writes one importable .osz
                  (audio + every .osu); --out map.osu writes a bare .osu (one difficulty only).
                  --temp is sampling temperature (0.8); --dynamics is how much denser loud sections
                  get than quiet ones (0.35; 0 = even); --bursts plays more quarter-beat bursts
                  (0.3 more, 0.6 many more) or fewer (-0.6), where the model finds them likeliest;
                  0 = as the model. Runs in plain C# on the CPU.
            """);
    }
}
