namespace TaikoMapper.Ml.Runtime.Weights;

/// <summary>
/// The trained style model's parameters as plain row-major arrays, with the dimensions checked against
/// each other. Mirrors <c>TaikoStyleModel</c>: feature projection, author and token embeddings, a
/// single-layer GRU (gate rows ordered reset, update, new — PyTorch's layout) and the output head.
/// </summary>
public sealed class StyleModelWeights
{
    /// <summary>
    /// Number of output tokens, read from the head: 10 with drum rolls and swells, 5 (none, don, kat, large don,
    /// large kat) for models trained before them.
    /// </summary>
    public int Vocab { get; }

    public int FeatureCount { get; }
    public int DModel { get; }
    public int DHidden { get; }
    public int AuthorCount { get; }

    /// <summary>[DModel, FeatureCount]</summary>
    public float[] FeatureProjection { get; }
    /// <summary>[DModel]</summary>
    public float[] FeatureProjectionBias { get; }
    /// <summary>[AuthorCount, DModel]</summary>
    public float[] AuthorEmbedding { get; }
    /// <summary>[Vocab + 1, DModel]; the last row is the start-of-sequence token.</summary>
    public float[] TokenEmbedding { get; }
    /// <summary>[3·DHidden, DModel]</summary>
    public float[] GruInput { get; }
    /// <summary>[3·DHidden, DHidden]</summary>
    public float[] GruHidden { get; }
    /// <summary>[3·DHidden]</summary>
    public float[] GruInputBias { get; }
    /// <summary>[3·DHidden]</summary>
    public float[] GruHiddenBias { get; }
    /// <summary>[Vocab, DHidden]</summary>
    public float[] Head { get; }
    /// <summary>[Vocab]</summary>
    public float[] HeadBias { get; }

    public StyleModelWeights(
        int featureCount, int dModel, int dHidden, int authorCount,
        float[] featureProjection, float[] featureProjectionBias,
        float[] authorEmbedding, float[] tokenEmbedding,
        float[] gruInput, float[] gruHidden, float[] gruInputBias, float[] gruHiddenBias,
        float[] head, float[] headBias)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(featureCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dModel);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(dHidden);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(authorCount);
        ArgumentNullException.ThrowIfNull(headBias);
        if (headBias.Length < 2)
            throw new InvalidDataException($"The head predicts {headBias.Length} tokens; expected at least 2.");

        Vocab = headBias.Length;
        FeatureCount = featureCount;
        DModel = dModel;
        DHidden = dHidden;
        AuthorCount = authorCount;
        FeatureProjection = Check(featureProjection, dModel * featureCount, nameof(featureProjection));
        FeatureProjectionBias = Check(featureProjectionBias, dModel, nameof(featureProjectionBias));
        AuthorEmbedding = Check(authorEmbedding, authorCount * dModel, nameof(authorEmbedding));
        TokenEmbedding = Check(tokenEmbedding, (Vocab + 1) * dModel, nameof(tokenEmbedding));
        GruInput = Check(gruInput, 3 * dHidden * dModel, nameof(gruInput));
        GruHidden = Check(gruHidden, 3 * dHidden * dHidden, nameof(gruHidden));
        GruInputBias = Check(gruInputBias, 3 * dHidden, nameof(gruInputBias));
        GruHiddenBias = Check(gruHiddenBias, 3 * dHidden, nameof(gruHiddenBias));
        Head = Check(head, Vocab * dHidden, nameof(head));
        HeadBias = Check(headBias, Vocab, nameof(headBias));
    }

    /// <summary>Loads a <c>model.dat</c> written by TorchSharp (no TorchSharp needed).</summary>
    public static StyleModelWeights Load(string path) => FromStateDict(StateDictReader.Read(path));

    /// <inheritdoc cref="Load(string)"/>
    public static StyleModelWeights Load(Stream stream) => FromStateDict(StateDictReader.Read(stream));

    /// <summary>Maps TorchSharp's parameter names onto the model's parts and checks every shape.</summary>
    public static StyleModelWeights FromStateDict(IReadOnlyDictionary<string, WeightTensor> tensors)
    {
        ArgumentNullException.ThrowIfNull(tensors);
        if (tensors.ContainsKey("_gru.weight_ih_l1"))
            throw new NotSupportedException("Only single-layer GRU models are supported.");

        var featProj = Get(tensors, "_featProj.weight", rank: 2);
        var dModel = (int)featProj.Shape[0];
        var featureCount = (int)featProj.Shape[1];
        var authors = Get(tensors, "_authorEmb.weight", rank: 2);
        var gruHidden = Get(tensors, "_gru.weight_hh_l0", rank: 2);
        var dHidden = (int)gruHidden.Shape[1];

        return new StyleModelWeights(
            featureCount, dModel, dHidden, (int)authors.Shape[0],
            featProj.Values,
            Get(tensors, "_featProj.bias", rank: 1).Values,
            authors.Values,
            Get(tensors, "_tokenEmb.weight", rank: 2).Values,
            Get(tensors, "_gru.weight_ih_l0", rank: 2).Values,
            gruHidden.Values,
            Get(tensors, "_gru.bias_ih_l0", rank: 1).Values,
            Get(tensors, "_gru.bias_hh_l0", rank: 1).Values,
            Get(tensors, "_head.weight", rank: 2).Values,
            Get(tensors, "_head.bias", rank: 1).Values);
    }

    private static WeightTensor Get(IReadOnlyDictionary<string, WeightTensor> tensors, string name, int rank)
    {
        if (!tensors.TryGetValue(name, out var tensor))
            throw new InvalidDataException($"The model file has no '{name}' weight — is it a taiko style model?");
        if (tensor.Shape.Length != rank)
            throw new InvalidDataException($"Weight '{name}' has rank {tensor.Shape.Length}, expected {rank}.");
        return tensor;
    }

    private static float[] Check(float[] values, int expectedLength, string name)
    {
        ArgumentNullException.ThrowIfNull(values, name);
        if (values.Length != expectedLength)
            throw new InvalidDataException($"Weight '{name}' has {values.Length} values, expected {expectedLength}.");
        return values;
    }
}
