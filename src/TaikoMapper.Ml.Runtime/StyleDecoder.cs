namespace TaikoMapper.Ml.Runtime;

/// <summary>
/// Decodes one sequence in a fixed style: holds the GRU state and its scratch buffers, so a tick allocates
/// nothing. Not thread-safe — use one per thread (they are cheap: create them with
/// <see cref="StyleModelRuntime.CreateDecoder"/>).
/// </summary>
public sealed class StyleDecoder
{
    private readonly StyleModelRuntime _runtime;
    private readonly int _hidden;
    private readonly float[] _tokenGates;  // [Vocab + 1, 3H]: W_ih·(b_f + style + tokenEmb[token]) + b_ih
    private readonly float[] _state;       // [H]
    private readonly float[] _inputGates;  // [3H]
    private readonly float[] _hiddenGates; // [3H]

    internal StyleDecoder(StyleModelRuntime runtime, ReadOnlySpan<float> style)
    {
        var w = runtime.Weights;
        if (style.Length != w.DModel)
            throw new ArgumentException($"The style vector has {style.Length} values, expected {w.DModel}.", nameof(style));

        _runtime = runtime;
        _hidden = w.DHidden;
        var gates = 3 * _hidden;
        _state = new float[_hidden];
        _inputGates = new float[gates];
        _hiddenGates = new float[gates];
        _tokenGates = new float[(w.Vocab + 1) * gates];

        // Everything the GRU's input side sees except the features is fixed per previous token.
        var d = w.DModel;
        var constant = new double[d];
        for (var token = 0; token <= w.Vocab; token++)
        {
            var embedding = w.TokenEmbedding.AsSpan(token * d, d);
            for (var k = 0; k < d; k++)
                constant[k] = (double)w.FeatureProjectionBias[k] + style[k] + embedding[k];

            var row = _tokenGates.AsSpan(token * gates, gates);
            for (var i = 0; i < gates; i++)
            {
                var sum = (double)w.GruInputBias[i];
                var weights = w.GruInput.AsSpan(i * d, d);
                for (var k = 0; k < d; k++)
                    sum += weights[k] * constant[k];
                row[i] = (float)sum;
            }
        }
    }

    /// <summary>The GRU hidden state ([DHidden]) after the last <see cref="Step"/>.</summary>
    public ReadOnlySpan<float> State => _state;

    /// <summary>Back to the start of a sequence (zero hidden state).</summary>
    public void Reset() => Array.Clear(_state);

    /// <summary>
    /// Advances one tick: feeds this tick's <paramref name="features"/> and the token emitted on the tick
    /// before (<see cref="StyleModelRuntime.Bos"/> at the first tick), and writes this tick's token
    /// <paramref name="logits"/> ([<see cref="StyleModelRuntime.Vocab"/>]).
    /// </summary>
    public void Step(ReadOnlySpan<float> features, int previousToken, Span<float> logits)
    {
        var w = _runtime.Weights;
        if (features.Length != w.FeatureCount)
            throw new ArgumentException($"Expected {w.FeatureCount} features, got {features.Length}.", nameof(features));
        ArgumentOutOfRangeException.ThrowIfNegative(previousToken);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(previousToken, w.Vocab);
        if (logits.Length != w.Vocab)
            throw new ArgumentException($"Expected room for {w.Vocab} logits.", nameof(logits));

        var h = _hidden;
        var gates = 3 * h;

        VectorMath.MatVec(_runtime.FeatureGates, features, _inputGates);
        var tokenGates = _tokenGates.AsSpan(previousToken * gates, gates);
        for (var i = 0; i < gates; i++)
            _inputGates[i] += tokenGates[i];

        VectorMath.MatVec(w.GruHidden, _state, _hiddenGates);
        for (var i = 0; i < gates; i++)
            _hiddenGates[i] += w.GruHiddenBias[i];

        // PyTorch GRU, gate blocks ordered reset | update | new:
        //   r = σ(i_r + h_r), z = σ(i_z + h_z), n = tanh(i_n + r·h_n), h' = (1 − z)·n + z·h
        for (var i = 0; i < h; i++)
        {
            var r = VectorMath.Sigmoid(_inputGates[i] + _hiddenGates[i]);
            var z = VectorMath.Sigmoid(_inputGates[h + i] + _hiddenGates[h + i]);
            var n = MathF.Tanh(_inputGates[2 * h + i] + r * _hiddenGates[2 * h + i]);
            _state[i] = (1f - z) * n + z * _state[i];
        }

        VectorMath.MatVec(w.Head, _state, logits);
        for (var v = 0; v < logits.Length; v++)
            logits[v] += w.HeadBias[v];
    }

    /// <summary>
    /// Decodes a whole sequence from the start state, feeding each sampled token back in: temperature
    /// sampling with a <see cref="Random"/> seeded by <paramref name="seed"/> — the same procedure, and the
    /// same random draws, as the TorchSharp generator. Returns token ids.
    /// </summary>
    /// <param name="allowed">
    /// Optional: which token may follow which, [Vocab + 1, Vocab] row-major (row = previous token, the last row the
    /// start of the sequence). A token not allowed after the previous one is never sampled; the rest share its
    /// probability. Null lets anything follow anything.
    /// </param>
    /// <param name="unsharpened">
    /// Optional: tokens drawn at their own probability, which the temperature leaves alone ([Vocab]). A temperature
    /// below 1 suppresses a rare token whose probability is spread thinly over many ticks far more than it sharpens
    /// anything else. The tick's one random draw first decides, at their summed probability, whether it takes one of
    /// these tokens; if not, the rest are sampled at the temperature. Null applies the temperature to every token.
    /// </param>
    /// <param name="weights">
    /// Optional, with <paramref name="unsharpened"/>: what the unsharpened draw divides each token's probability by
    /// ([Vocab], all positive), before renormalizing. Training's class weights undo their skew (a model trained with
    /// weights learns each token's probability scaled by its weight); a larger weight makes a token rarer still. Null
    /// takes the model's probabilities as they are.
    /// </param>
    /// <param name="allowedAt">
    /// Optional: per tick ([features.Count]), which tokens may be sampled on that tick ([Vocab]), on top of
    /// <paramref name="allowed"/>. A null row adds nothing; rows may be shared between ticks. Where a tick's row and the
    /// transition from the previous token together would leave no token, the row is ignored for that tick.
    /// </param>
    /// <param name="restProbability">
    /// Optional output ([features.Count]): per tick, the model's own probability of no note (token 0), before the
    /// temperature, the masks and the weights — how much the model, given the song and the tokens so far, expected a
    /// rest there.
    /// </param>
    /// <param name="scales">
    /// Optional: what the temperature draw multiplies each token's probability by ([Vocab], all positive), after the
    /// temperature and before renormalizing, so a token's rate there can be set apart from its sharpening. The
    /// <paramref name="unsharpened"/> draw is left alone. Null multiplies nothing.
    /// </param>
    /// <param name="probabilities">
    /// Optional output ([features.Count × Vocab], row-major): per tick, the model's own probability of each token, before
    /// the temperature, the masks and the weights (<paramref name="restProbability"/> is its first column).
    /// </param>
    public int[] Decode(
        IReadOnlyList<float[]> features, double temperature, int seed,
        bool[]? allowed = null, bool[]? unsharpened = null, float[]? weights = null,
        IReadOnlyList<bool[]?>? allowedAt = null, float[]? restProbability = null, float[]? scales = null,
        float[]? probabilities = null)
    {
        ArgumentNullException.ThrowIfNull(features);
        var vocab = _runtime.Vocab;
        if (allowed is not null && allowed.Length != (vocab + 1) * vocab)
            throw new ArgumentException($"Expected a {vocab + 1} × {vocab} table of allowed transitions.", nameof(allowed));
        if (unsharpened is not null && unsharpened.Length != vocab)
            throw new ArgumentException($"Expected one flag per token ({vocab}).", nameof(unsharpened));
        if (weights is not null && (weights.Length != vocab || weights.Any(w => !(w > 0) || !float.IsFinite(w))))
            throw new ArgumentException($"Expected one positive weight per token ({vocab}).", nameof(weights));
        if (allowedAt is not null && (allowedAt.Count != features.Count || allowedAt.Any(row => row is not null && row.Length != vocab)))
            throw new ArgumentException($"Expected one row per tick ({features.Count}), each null or one flag per token ({vocab}).", nameof(allowedAt));
        if (restProbability is not null && restProbability.Length != features.Count)
            throw new ArgumentException($"Expected room for one probability per tick ({features.Count}).", nameof(restProbability));
        if (scales is not null && (scales.Length != vocab || scales.Any(s => !(s > 0) || !float.IsFinite(s))))
            throw new ArgumentException($"Expected one positive scale per token ({vocab}).", nameof(scales));
        if (probabilities is not null && probabilities.Length != features.Count * vocab)
            throw new ArgumentException($"Expected room for {features.Count} × {vocab} probabilities.", nameof(probabilities));
        Reset();

        Span<float> logWeights = stackalloc float[vocab];
        for (var i = 0; i < vocab; i++)
            logWeights[i] = weights is null ? 0f : MathF.Log(weights[i]);

        var rng = new Random(seed);
        var temp = (float)Math.Max(temperature, 1e-3);

        // p^(1/T)·s = exp((logit + T·ln s) / T): a scale is an offset on the logit before the temperature divides it.
        Span<float> scaleOffsets = scales is null ? [] : stackalloc float[vocab];
        for (var i = 0; i < scaleOffsets.Length; i++)
            scaleOffsets[i] = temp * MathF.Log(scales![i]);
        Span<float> logits = stackalloc float[vocab];
        Span<float> probs = stackalloc float[vocab];

        var tokens = new int[features.Count];
        var previous = _runtime.Bos;
        for (var t = 0; t < tokens.Length; t++)
        {
            Step(features[t], previous, logits);
            if (restProbability is not null || probabilities is not null)
            {
                Softmax(logits, 1f, probs);
                if (restProbability is not null)
                    restProbability[t] = probs[0];
                if (probabilities is not null)
                    probs.CopyTo(probabilities.AsSpan(t * vocab, vocab));
            }
            if (allowed is not null)
                Mask(logits, allowed.AsSpan(previous * vocab, vocab));
            if (allowedAt?[t] is { } row && LeavesAny(logits, row))
                Mask(logits, row);
            var r = rng.NextDouble();
            if (unsharpened is null)
            {
                Offset(logits, scaleOffsets);
                Softmax(logits, temp, probs);
                previous = tokens[t] = Sample(probs, r);
            }
            else
                previous = tokens[t] = SampleSplit(logits, temp, unsharpened, logWeights, scaleOffsets, probs, r);
        }
        return tokens;
    }

    /// <summary>
    /// Samples with <paramref name="r"/>: the <paramref name="unsharpened"/> tokens at their own probability with the
    /// weights divided out, the rest at <paramref name="temperature"/> in what is left, shifted by
    /// <paramref name="scaleOffsets"/> (none if empty). Overwrites <paramref name="logits"/>.
    /// </summary>
    private static int SampleSplit(
        Span<float> logits, float temperature, ReadOnlySpan<bool> unsharpened, ReadOnlySpan<float> logWeights,
        ReadOnlySpan<float> scaleOffsets, Span<float> probs, double r)
    {
        for (var i = 0; i < logits.Length; i++)
            probs[i] = logits[i] - logWeights[i]; // p ∝ p_model / weight
        Softmax(probs, 1f, probs);
        var mass = 0.0;
        var lastUnsharpened = -1;
        for (var i = 0; i < probs.Length; i++)
            if (unsharpened[i] && probs[i] > 0)
            {
                mass += probs[i];
                lastUnsharpened = i;
            }

        if (r < mass || mass >= 1.0 - 1e-9)
        {
            var acc = 0.0;
            for (var i = 0; i < probs.Length; i++)
                if (unsharpened[i] && probs[i] > 0 && (acc += probs[i]) >= r)
                    return i;
            return lastUnsharpened; // rounding left r past their total
        }

        for (var i = 0; i < logits.Length; i++)
            if (unsharpened[i])
                logits[i] = float.NegativeInfinity;
        Offset(logits, scaleOffsets);
        Softmax(logits, temperature, probs);
        return Sample(probs, (r - mass) / (1.0 - mass));
    }

    /// <summary>Adds <paramref name="offsets"/> to <paramref name="logits"/>; empty offsets leave them untouched.</summary>
    private static void Offset(Span<float> logits, ReadOnlySpan<float> offsets)
    {
        for (var i = 0; i < offsets.Length; i++)
            logits[i] += offsets[i];
    }

    /// <summary>Whether some token not masked out yet is also in <paramref name="allowed"/>.</summary>
    private static bool LeavesAny(ReadOnlySpan<float> logits, ReadOnlySpan<bool> allowed)
    {
        for (var i = 0; i < logits.Length; i++)
            if (allowed[i] && !float.IsNegativeInfinity(logits[i]))
                return true;
        return false;
    }

    private static void Mask(Span<float> logits, ReadOnlySpan<bool> allowed)
    {
        for (var i = 0; i < logits.Length; i++)
            if (!allowed[i])
                logits[i] = float.NegativeInfinity;
    }

    private static void Softmax(ReadOnlySpan<float> logits, float temperature, Span<float> probs)
    {
        var max = float.NegativeInfinity;
        for (var i = 0; i < logits.Length; i++)
            max = MathF.Max(max, logits[i] / temperature);

        var sum = 0f;
        for (var i = 0; i < logits.Length; i++)
            sum += probs[i] = MathF.Exp(logits[i] / temperature - max);
        for (var i = 0; i < probs.Length; i++)
            probs[i] /= sum;
    }

    private static int Sample(ReadOnlySpan<float> probs, double r)
    {
        var acc = 0.0;
        for (var i = 0; i < probs.Length; i++)
        {
            acc += probs[i];
            if (r <= acc)
                return i;
        }
        for (var i = probs.Length - 1; i > 0; i--) // rounding left r past the total: the last token that can occur
            if (probs[i] > 0)
                return i;
        return 0;
    }
}
