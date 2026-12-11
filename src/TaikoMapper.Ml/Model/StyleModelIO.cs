using System.Text.Json;
using static TorchSharp.torch;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Model;

/// <summary>
/// Everything inference needs about a trained model besides its weights: the dimensions to
/// reconstruct it, the grid resolution it was trained at, the feature layout, and the
/// author → embedding-id map (so a generate command can resolve an author by name).
/// </summary>
public sealed record ModelConfig(
    int FeatureCount,
    int TicksPerBeat,
    int DModel,
    int DHidden,
    int Layers,
    Dictionary<string, int> Authors,
    string[] FeatureNames)
{
    public int AuthorCount => Authors.Count;

    /// <summary>The model's vocabulary size; configs written before drum rolls and swells don't say, and are 5.</summary>
    public int Vocab { get; init; } = TaikoTokens.HitsOnly;

    /// <summary>
    /// The weight training's loss gave a tick with no note or a roll's hold, every other token weighing 1
    /// (<see cref="TaikoTokens.ClassWeights"/>): the model overstates a placed token's odds by its inverse. Configs written
    /// before it was saved don't say, and are 0.2: the floor, which any corpus at 48 ticks per beat falls to.
    /// </summary>
    public float FillerWeight { get; init; } = 0.2f;

    /// <summary>
    /// How much likelier than the model's own probability (training's class weights divided out) generation makes a
    /// drum-roll start, by the difficulty's target stars. It is measured per model: at model-v4's rate, model-v5 started a
    /// quarter as many drum rolls, though on human maps both put human-like odds on them. Configs that don't say get
    /// model-v4's <see cref="TaikoTokens.DrumRollDamping"/>.
    /// </summary>
    public IReadOnlyList<RateAt> DrumRollRate { get; init; } = [new(0.0, TaikoTokens.DrumRollDamping)];

    /// <summary>
    /// How much likelier than the model's own probability generation makes a swell start, by target stars. Configs that
    /// don't say get model-v4's <see cref="TaikoTokens.SwellBoost"/>.
    /// </summary>
    public IReadOnlyList<RateAt> SwellRate { get; init; } = [new(0.0, TaikoTokens.SwellBoost)];

    /// <summary>
    /// How much likelier generation makes a finisher (a big don or kat) than the temperature draw would, by target stars.
    /// Configs that don't say leave finishers as drawn (1).
    /// </summary>
    public IReadOnlyList<RateAt> FinisherRate { get; init; } = [new(0.0, 1f)];
}

/// <summary>
/// One point of a model's rate curve (<see cref="ModelConfig.DrumRollRate"/>, <see cref="ModelConfig.SwellRate"/>,
/// <see cref="ModelConfig.FinisherRate"/>): for a difficulty targeting <paramref name="Stars"/>, generation scales the
/// token's probability by <paramref name="Factor"/>.
/// </summary>
public sealed record RateAt(double Stars, float Factor)
{
    /// <summary>
    /// A curve's factor at <paramref name="stars"/>: log-linear between its points, flat before the first and after the
    /// last, so a curve of one point is that factor exactly, at any stars.
    /// </summary>
    public static float On(IReadOnlyList<RateAt> curve, double stars)
    {
        ArgumentNullException.ThrowIfNull(curve);
        if (curve.Count == 0 || curve.Any(p => p is null || !double.IsFinite(p.Stars) || !(p.Factor > 0) || !float.IsFinite(p.Factor)))
            throw new InvalidDataException("A rate curve needs at least one point, each with finite stars and a positive factor.");

        var points = curve.OrderBy(p => p.Stars).ToArray();
        if (stars <= points[0].Stars)
            return points[0].Factor;
        if (stars >= points[^1].Stars)
            return points[^1].Factor;

        var upper = Array.FindIndex(points, p => p.Stars > stars);
        var (a, b) = (points[upper - 1], points[upper]);
        var f = (stars - a.Stars) / (b.Stars - a.Stars);
        return (float)Math.Exp(Math.Log(a.Factor) + f * (Math.Log(b.Factor) - Math.Log(a.Factor)));
    }
}

/// <summary>Saves/loads a <see cref="TaikoStyleModel"/> as weights (<c>.dat</c>) plus a <c>.json</c> config sidecar.</summary>
public static class StyleModelIo
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static void Save(TaikoStyleModel model, ModelConfig config, string path)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(config);
        model.save(path);
        File.WriteAllText(path + ".json", JsonSerializer.Serialize(config, JsonOptions));
    }

    /// <summary>Reads only the <c>.json</c> sidecar — all that generation needs besides the weights.</summary>
    public static ModelConfig LoadConfig(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return JsonSerializer.Deserialize<ModelConfig>(File.ReadAllText(path + ".json"))
               ?? throw new InvalidDataException($"Missing/invalid model config: {path}.json");
    }

    /// <summary>Loads the TorchSharp model (for training / evaluation); generation uses <c>StyleModelRuntime</c> instead.</summary>
    public static (TaikoStyleModel model, ModelConfig config) Load(string path, Device? device = null)
    {
        var config = LoadConfig(path);
        var model = new TaikoStyleModel(config.FeatureCount, config.AuthorCount, config.DModel, config.DHidden, config.Layers, config.Vocab);
        model.load(path); // weights load onto CPU
        if (device is not null)
            model.MoveTo(device);
        return (model, config);
    }
}
