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
