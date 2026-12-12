using TaikoMapper.Audio.Decoding;
using TaikoMapper.Audio.Grid;
using TaikoMapper.Audio.Onsets;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.Difficulty;
using TaikoMapper.Domain.Chart;
using TaikoMapper.Domain.Timing;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Representation;
using TaikoMapper.Ml.Runtime;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// Generates taiko charts from audio with a trained model, in a learned author's style (or the generic
/// one). Analyses the audio on the same grid the model was trained on, then decodes tokens
/// <b>autoregressively</b> — one tick at a time, feeding each emitted token back in — with temperature
/// sampling from a seeded RNG (deterministic given the seed). The model runs in plain C#
/// (<see cref="StyleModelRuntime"/>): no TorchSharp at generation time.
/// </summary>
/// <remarks>
/// The model only <i>conditions</i> on a target difficulty, so its raw output overshoots/undershoots the
/// request. Each difficulty therefore binary-searches the conditioning value until the <b>official</b> star
/// rating of the decoded chart hits its target. When even the model's easiest setting is too hard (easy
/// targets on fast songs), a second search thins that easiest output (<see cref="NoteThinner"/>) instead.
/// Every attempt has its streams cut to what a human map of the target rating plays (<see cref="StreamBreaker"/>),
/// where the model itself expected rests as it decoded, before it is rated, so the search makes up for the removed
/// notes. Asked for more or fewer quarter-beat bursts (<see cref="GenerationOptions.Bursts"/>), every attempt first has
/// them added or removed where the model found them likeliest (<see cref="BurstFiller"/>), and the chosen chart keeps the
/// share of finishers the difficulty has without them (<see cref="FinisherShare"/>).
/// A mapset's difficulties all reuse the one audio analysis, so they share the same timing.
/// </remarks>
public sealed class StyleGenerator
{
    private const double SectionWindowMs = 4000.0; // ±, so a section is about four bars

    private static readonly int OnsetStrengthIndex = Array.IndexOf(MapFeatureExtractor.FeatureNames, "onset_strength");

    private readonly Func<TaikoChart, DifficultySettings, double> _rate;
    private readonly PlayabilityGuard _guard;

    /// <param name="rate">
    /// Chart → star rating. Defaults to the official calculator, on the chart written with its difficulty's settings
    /// (<see cref="SettingsByStars"/>); tests inject a cheap function.
    /// </param>
    /// <param name="guard">Post-decode playability net (rate cap + mono-streak cap). Defaults applied if null.</param>
    public StyleGenerator(Func<TaikoChart, double>? rate = null, PlayabilityGuard? guard = null)
    {
        _rate = rate is null
            ? (chart, settings) => TaikoDifficulty.StarRating(TaikoBeatmapBuilder.Build(chart, settings: settings))
            : (chart, _) => rate(chart);
        _guard = guard ?? new PlayabilityGuard();
    }

    /// <summary>
    /// Generates a mapset: one difficulty-targeted chart per request, in order. The audio is analysed once,
    /// so every difficulty shares its timing. <paramref name="authorId"/> &lt; 0 means no author: the generic
    /// style (the mean of every learned author). <paramref name="cancellationToken"/> is checked between attempts.
    /// </summary>
    public IReadOnlyList<GeneratedDifficulty> GenerateMapset(
        string audioPath,
        StyleModelRuntime model,
        ModelConfig config,
        int authorId,
        IReadOnlyList<DifficultyRequest> difficulties,
        GenerationOptions? options = null,
        Action<GenerationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(audioPath);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(difficulties);
        if (difficulties.Count == 0)
            throw new ArgumentException("Ask for at least one difficulty.", nameof(difficulties));
        if (difficulties.Any(d => !double.IsFinite(d.TargetStars) || d.TargetStars <= 0))
            throw new ArgumentException("Every target star rating must be a positive number.", nameof(difficulties));
        if (config.FeatureCount != model.FeatureCount)
            throw new InvalidDataException($"The model takes {model.FeatureCount} features but its config says {config.FeatureCount}.");

        options ??= new GenerationOptions();
        if (!double.IsFinite(options.Bursts) || options.Bursts is < -1 or > 1)
            throw new ArgumentException("Bursts must be between −1 (fewer) and 1 (more); 0 is as the model.", nameof(options));
        var names = TaikoDifficultyNames.Resolve(difficulties);
        var count = difficulties.Count;

        progress?.Invoke(new GenerationProgress(GenerationStage.Analyzing, -1, count, null, 0, 0.0));
        var song = Analyze(audioPath, config, options.Bpm, options.Offset);
        cancellationToken.ThrowIfCancellationRequested();

        var decoder = model.CreateDecoder(authorId < 0 ? model.GenericStyleVector() : model.StyleVector(authorId));
        var transitions = TaikoTokens.Transitions(model.Vocab); // rolls stay well-formed; null for hits-only models
        var unsharpened = TaikoTokens.Unsharpened(model.Vocab); // drum-roll starts and swells, untouched by the temperature
        var quarterOffBeats = song.IsEmpty || options.Bursts == 0 ? null : QuarterOffBeats(song);
        var vocab = model.Vocab;
        var authorName = authorId < 0
            ? "generic"
            : config.Authors.FirstOrDefault(kv => kv.Value == authorId).Key ?? "model";

        // Same conditioning + token rates + bursts + thinning + stream limits + seed ⇒ same chart. Every search starts at
        // 0.5, 0.25…, so difficulties repeat each other's attempts (those with the same rates), and a difficulty asked for
        // more or fewer bursts searches without them too: decode each conditioning and rate each variant once (at each
        // OD: it enters the rating).
        var decoded = new Dictionary<(double Conditioning, TokenRates Rates), (TaikoToken[] Tokens, float[] RestProbability, float[]? Probabilities)>();
        var rated = new Dictionary<(double Conditioning, TokenRates Rates, double Bursts, double MinGapMs, int MaxNotes, StreamLimits Limits, DifficultySettings Settings), (TaikoChart Chart, double Stars, TaikoToken[] Tokens)>();

        (TaikoChart Chart, double Stars, TaikoToken[] Tokens) Rate(
            double conditioning, TokenRates rates, double bursts, double minGapMs, int maxNotes, StreamLimits limits, DifficultySettings settings)
        {
            if (rated.TryGetValue((conditioning, rates, bursts, minGapMs, maxNotes, limits, settings), out var known))
                return known;
            if (!decoded.TryGetValue((conditioning, rates), out var decode))
            {
                var weights = unsharpened is null
                    ? null
                    : TaikoTokens.UnsharpenedWeights(model.Vocab, config.FillerWeight, rates.DrumRoll, rates.Swell);
                var scales = TaikoTokens.SharpenedScales(model.Vocab, rates.Finisher);
                decoded[(conditioning, rates)] = decode = DecodeTokens(song, decoder, transitions, unsharpened, weights, scales, quarterOffBeats is not null, vocab, conditioning, options);
            }
            var tokens = bursts == 0
                ? decode.Tokens
                : _guard.Apply(BurstFiller.Apply(decode.Tokens, quarterOffBeats!, song.TicksPerBeat / 4, decode.Probabilities, vocab, bursts), song.TickTimesMs);

            var final = minGapMs > 0 || maxNotes != int.MaxValue
                ? NoteThinner.Thin(tokens, song.TickTimesMs, song.MetricLevels, song.OnsetStrength, minGapMs, maxNotes)
                : tokens;
            if (limits != StreamLimits.None)
            {
                // Cut where the model expected a rest as it decoded. Removing a note between two mono streaks joins
                // them: cap their length again.
                var broken = StreamBreaker.Break(final, song.TicksPerBeat, song.MetricLevels, decode.RestProbability, limits, options.Seed);
                final = _guard.Apply(broken, song.TickTimesMs);
            }
            var chart = ToChart(song, authorName, final);
            return rated[(conditioning, rates, bursts, minGapMs, maxNotes, limits, settings)] = (chart, _rate(chart, settings), final);
        }

        var results = new GeneratedDifficulty[count];
        for (var i = 0; i < count; i++)
        {
            var index = i;
            var target = difficulties[index].TargetStars;
            var tolerance = options.Tolerance;
            var limits = options.BreakStreams ? StreamLimits.For(target) : StreamLimits.None;
            var rates = TokenRates.For(config, target);
            var settings = SettingsByStars.For(target);
            if (song.IsEmpty)
            {
                results[index] = new GeneratedDifficulty(names[index], target, song.EmptyChart, 0.0, 0.0, 0, Settings: settings);
                progress?.Invoke(new GenerationProgress(GenerationStage.DifficultyDone, index, count, names[index], 0, 0.0));
                continue;
            }

            var attempt = 0;
            double Try(double conditioning, double bursts, double minGapMs, int maxNotes = int.MaxValue)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stars = Rate(conditioning, rates, bursts, minGapMs, maxNotes, limits, settings).Stars;
                progress?.Invoke(new GenerationProgress(GenerationStage.Attempt, index, count, names[index], ++attempt, stars));
                return stars;
            }

            (double Conditioning, double MinGapMs, int MaxNotes, double Stars, int Iteration) Search(double bursts)
            {
                // 1) Steer the model: search its difficulty conditioning.
                var start = attempt;
                var (conditioning, starRating, iterations) = SearchConditioning(c => Try(c, bursts, 0.0), target, tolerance, options.MaxIterations);
                var best = (Conditioning: conditioning, MinGapMs: 0.0, MaxNotes: int.MaxValue, Stars: starRating, Iteration: start + iterations);
                bool Closer(double stars) => Math.Abs(stars - target) < Math.Abs(best.Stars - target);

                // 2) Still too hard? The model's easiest setting can't go lower (fast songs), so thin its
                //    easiest output, searching the minimum gap between notes until the target is reached.
                if (starRating > target + tolerance)
                {
                    var easiest = Try(0.0, bursts, 0.0);
                    if (Closer(easiest))
                        best = (0.0, 0.0, int.MaxValue, easiest, attempt);

                    if (easiest > target + tolerance)
                    {
                        // The search variable x = 1 − gap / MaxGap makes the rating rise with x, as the search expects.
                        var afterEasiest = attempt;
                        var (x, thinnedStars, thinIteration) = SearchConditioning(v => Try(0.0, bursts, GapFor(v)), target, tolerance, options.MaxIterations);
                        if (Closer(thinnedStars))
                            best = (0.0, GapFor(x), int.MaxValue, thinnedStars, afterEasiest + thinIteration);

                        // 3) The gap moves in coarse steps (a note every beat, every two beats…). If the target
                        //    falls between two steps, start from the denser one and keep its strongest notes up
                        //    to a budget, searching the budget between the two steps' note counts.
                        if (Math.Abs(best.Stars - target) > tolerance)
                        {
                            var gapTries = rated
                                .Where(kv => kv.Key.Conditioning == 0.0 && kv.Key.Rates == rates && kv.Key.Bursts == bursts && kv.Key.MaxNotes == int.MaxValue && kv.Key.Limits == limits && kv.Key.Settings == settings)
                                .Select(kv => (kv.Key.MinGapMs, kv.Value.Stars, Notes: kv.Value.Chart.NoteCount))
                                .ToList();
                            var denser = gapTries.Where(t => t.Stars > target).MinBy(t => t.Stars);
                            var sparser = gapTries.Where(t => t.Stars < target).OrderByDescending(t => t.Stars).Select(t => t.Notes).FirstOrDefault();
                            int Budget(double v) => sparser + (int)Math.Round(v * (denser.Notes - sparser));

                            var afterGaps = attempt;
                            var (y, budgetStars, budgetIteration) = SearchConditioning(v => Try(0.0, bursts, denser.MinGapMs, Budget(v)), target, tolerance, options.MaxIterations);
                            if (Closer(budgetStars))
                                best = (0.0, denser.MinGapMs, Budget(y), budgetStars, afterGaps + budgetIteration);
                        }
                    }
                }
                return best;
            }

            // More or fewer bursts: their room lowers the conditioning (or raises it), and the model, playing as for an
            // easier map (or a harder one), places more finishers (or fewer). Keep the share of finishers this
            // difficulty has without the setting (FinisherShare); the rhythm stays, so the rating barely moves.
            var plainShare = options.Bursts == 0 ? 0.0 : FinisherShare.Of(Chosen(Search(0.0), 0.0).Tokens);
            var best = Search(options.Bursts);
            var (chosen, stars, _) = Chosen(best, options.Bursts);
            if (options.Bursts != 0)
            {
                var tokens = FinisherShare.Match(Chosen(best, options.Bursts).Tokens, plainShare, decoded[(best.Conditioning, rates)].Probabilities, vocab);
                chosen = ToChart(song, authorName, tokens);
                stars = _rate(chosen, settings);
            }

            (TaikoChart Chart, double Stars, TaikoToken[] Tokens) Chosen((double Conditioning, double MinGapMs, int MaxNotes, double Stars, int Iteration) found, double bursts) =>
                rated[(found.Conditioning, rates, bursts, found.MinGapMs, found.MaxNotes, limits, settings)];

            results[index] = new GeneratedDifficulty(
                names[index], target, chosen, stars, best.Conditioning, best.Iteration,
                best.MinGapMs, best.MaxNotes == int.MaxValue ? null : best.MaxNotes, settings);
            progress?.Invoke(new GenerationProgress(GenerationStage.DifficultyDone, index, count, names[index], best.Iteration, stars));
        }

        return results;
    }

    private static double GapFor(double u) => (1.0 - u) * NoteThinner.MaxGapMs;

    /// <summary>
    /// Binary-searches a conditioning value in [0, 1] so <paramref name="starRatingOf"/> approaches
    /// <paramref name="targetStars"/>, assuming star rating rises with the conditioning. Returns the best
    /// candidate seen (conditioning, its rating, the iteration it was found on). Pure — unit-testable.
    /// </summary>
    public static (double Conditioning, double StarRating, int Iterations) SearchConditioning(
        Func<double, double> starRatingOf, double targetStars, double tolerance, int maxIterations)
    {
        double lo = 0.0, hi = 1.0;
        double bestC = 0.5, bestSr = 0.0, bestErr = double.PositiveInfinity;
        var bestIter = 0;

        for (var iteration = 1; iteration <= maxIterations; iteration++)
        {
            var c = 0.5 * (lo + hi);
            var sr = starRatingOf(c);
            var err = Math.Abs(sr - targetStars);

            if (err < bestErr)
            {
                bestErr = err;
                bestC = c;
                bestSr = sr;
                bestIter = iteration;
            }

            if (err <= tolerance)
                break;

            if (sr < targetStars)
                lo = c; // harder needed ⇒ raise the conditioning
            else
                hi = c; // too hard ⇒ lower it
        }

        return (bestC, bestSr, bestIter);
    }

    private static SongAnalysis Analyze(string audioPath, ModelConfig config, double? bpm, double? offset)
    {
        var audio = AudioDecoder.Decode(audioPath);
        var analysis = new RhythmAnalyzer().Analyze(audio, bpm, offset);
        var grid = new GridAnalyzer().Build(analysis);
        var segments = analysis.Segments;
        var ticksPerBeat = config.TicksPerBeat;

        var onsets = grid.Onsets.Where(o => o.OnTick).OrderBy(o => o.SnappedMs).ToList();
        if (onsets.Count == 0)
            return SongAnalysis.Empty(new TaikoChart(segments, []));

        var tokenGrid = TokenGrid.Build(segments, ticksPerBeat, onsets[^1].SnappedMs);
        var features = new MapFeatureExtractor().Extract(tokenGrid, grid.Onsets, analysis.Onsets, 0.0);

        var tickTimes = new double[tokenGrid.Count];
        var metricLevels = new int[tokenGrid.Count];
        var onsetStrength = new float[tokenGrid.Count];
        for (var t = 0; t < tickTimes.Length; t++)
        {
            tickTimes[t] = tokenGrid.TimeMsOf(t);
            var segment = segments[tokenGrid.SegmentIndexOfTick(t)];
            metricLevels[t] = NoteThinner.MetricLevel(tokenGrid.LocalTickOf(t), ticksPerBeat, segment.BeatsPerMeasure);
            onsetStrength[t] = features[t][OnsetStrengthIndex];
        }

        return new SongAnalysis(segments, ticksPerBeat, tokenGrid, features, tickTimes, metricLevels, onsetStrength,
            SectionLoudness(analysis.Onsets, tickTimes), SwellMask.Build(onsetStrength, ticksPerBeat));
    }

    /// <summary>
    /// Per tick, how loud the song is around it — the mean spectral energy within ±<see cref="SectionWindowMs"/> —
    /// as a z-score over the song, clipped to ±2. Human maps follow it: across 79 songs, the note density of a
    /// human map's 4-bar windows correlated 0.71 with their loudness, and −0.20 with their onset count (what the
    /// model's own section feature, <c>local_density</c>, counts).
    /// </summary>
    internal static float[] SectionLoudness(OnsetEnvelope envelope, double[] tickTimesMs)
    {
        var frames = envelope.Count;
        var bands = envelope.BandCount;
        var loudness = new float[tickTimesMs.Length];
        if (frames == 0 || bands == 0 || loudness.Length == 0)
            return loudness;

        var prefix = new double[frames + 1];
        for (var f = 0; f < frames; f++)
        {
            var energy = 0.0;
            for (var b = 0; b < bands; b++)
                energy += envelope.Bands[f * bands + b];
            prefix[f + 1] = prefix[f] + energy;
        }

        int FrameOf(double ms) => Math.Clamp((int)Math.Round((ms / 1000.0 * envelope.SampleRate - envelope.FrameSize / 2.0) / envelope.HopSize), 0, frames);
        var raw = new double[loudness.Length];
        for (var t = 0; t < raw.Length; t++)
        {
            int f0 = FrameOf(tickTimesMs[t] - SectionWindowMs), f1 = FrameOf(tickTimesMs[t] + SectionWindowMs);
            raw[t] = f1 > f0 ? (prefix[f1] - prefix[f0]) / (f1 - f0) : 0.0;
        }

        var mean = raw.Average();
        var std = Math.Sqrt(raw.Average(v => (v - mean) * (v - mean)));
        if (std <= 0)
            return loudness;
        for (var t = 0; t < raw.Length; t++)
            loudness[t] = (float)Math.Clamp((raw[t] - mean) / std, -2.0, 2.0);
        return loudness;
    }

    /// <summary>
    /// Decodes the song at one conditioning value and applies the playability guards. Also returns, per tick, how likely
    /// the model thought a rest was there (<see cref="StyleDecoder.Decode"/>), which says where to cut its streams, and,
    /// when <paramref name="withProbabilities"/>, its probability of every token, which says where to add or remove
    /// bursts and finishers.
    /// </summary>
    private (TaikoToken[] Tokens, float[] RestProbability, float[]? Probabilities) DecodeTokens(
        SongAnalysis song, StyleDecoder decoder, bool[]? transitions, bool[]? unsharpened, float[]? unsharpenedWeights,
        float[]? sharpenedScales, bool withProbabilities, int vocab, double conditioning, GenerationOptions options)
    {
        if (options.Dynamics == 0.0)
            MapFeatureExtractor.SetDifficulty(song.Features, conditioning);
        else
            for (var t = 0; t < song.Features.Length; t++)
                MapFeatureExtractor.SetDifficulty(song.Features[t], conditioning * Math.Exp(options.Dynamics * song.SectionLoudness[t]));

        // Swells only over calm audio (SwellMask); a hits-only model has none to place.
        var rest = new float[song.Features.Length];
        var probabilities = withProbabilities ? new float[song.Features.Length * vocab] : null;
        var ids = decoder.Decode(song.Features, options.Temperature, options.Seed, transitions, unsharpened, unsharpenedWeights,
            transitions is null ? null : song.SwellMask, rest, sharpenedScales, probabilities);
        var tokens = new TaikoToken[ids.Length];
        for (var t = 0; t < ids.Length; t++)
            tokens[t] = (TaikoToken)ids[t];
        return (_guard.Apply(tokens, song.TickTimesMs), rest, probabilities);
    }

    /// <summary>Per tick, whether it is a quarter beat off the song's half-beat grid.</summary>
    private static bool[] QuarterOffBeats(SongAnalysis song)
    {
        var quarter = song.TicksPerBeat / 4;
        var offBeats = new bool[song.TickTimesMs.Length];
        for (var t = 0; t < offBeats.Length; t++)
        {
            var inBeat = song.TokenGrid.LocalTickOf(t) % song.TicksPerBeat;
            offBeats[t] = quarter > 0 && inBeat % quarter == 0 && inBeat % (2 * quarter) != 0;
        }
        return offBeats;
    }

    private static TaikoChart ToChart(SongAnalysis song, string authorName, TaikoToken[] tokens)
    {
        var tokenized = new TokenizedMap(authorName, song.Segments, song.TicksPerBeat, song.TokenGrid.SegmentCounts, tokens);
        return new MapTokenizer(song.TicksPerBeat).Decode(tokenized);
    }

    /// <summary>The reusable per-song analysis (everything but the conditioning column, which varies per attempt).</summary>
    private sealed class SongAnalysis(
        IReadOnlyList<TimingSegment> segments,
        int ticksPerBeat,
        TokenGrid tokenGrid,
        float[][] features,
        double[] tickTimesMs,
        int[] metricLevels,
        float[] onsetStrength,
        float[] sectionLoudness,
        bool[]?[]? swellMask)
    {
        public IReadOnlyList<TimingSegment> Segments { get; } = segments;
        public int TicksPerBeat { get; } = ticksPerBeat;
        public TokenGrid TokenGrid { get; } = tokenGrid;
        public float[][] Features { get; } = features;
        public double[] TickTimesMs { get; } = tickTimesMs;
        public int[] MetricLevels { get; } = metricLevels;
        public float[] OnsetStrength { get; } = onsetStrength;
        /// <summary>Per tick, the section's loudness as a clipped z-score (see <see cref="StyleGenerator.SectionLoudness"/>).</summary>
        public float[] SectionLoudness { get; } = sectionLoudness;
        /// <summary>Per tick, where a swell may start or go on (see <see cref="Inference.SwellMask"/>).</summary>
        public bool[]?[]? SwellMask { get; } = swellMask;
        public bool IsEmpty { get; private init; }
        public TaikoChart EmptyChart { get; private init; } = null!;

        public static SongAnalysis Empty(TaikoChart chart) =>
            new([], 0, null!, [], [], [], [], [], null) { IsEmpty = true, EmptyChart = chart };
    }
}
