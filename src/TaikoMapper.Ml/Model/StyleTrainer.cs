using TaikoMapper.Ml.Data;
using TaikoMapper.Ml.Representation;
using static TorchSharp.torch;

namespace TaikoMapper.Ml.Model;

/// <summary>
/// Trains a <see cref="TaikoStyleModel"/> on a <see cref="TaikoDataset"/> with class-weighted
/// cross-entropy (the empty <see cref="TaikoToken.None"/> dominates, so it is down-weighted) and
/// Adam, with the gradient's norm clipped to <see cref="Options.MaxGradNorm"/> (without it, a full-corpus
/// run blew up in its fourth epoch: loss 0.152 → 0.197). Deterministic given the seed.
/// </summary>
public sealed class StyleTrainer
{
    public sealed record Options(int Epochs = 20, int BatchSize = 8, double LearningRate = 1e-3, int Seed = 0, double MaxGradNorm = 1.0);

    /// <summary>How an epoch went: its mean loss and accuracy on placed (non-empty) ticks.</summary>
    public sealed record EpochResult(int Epoch, double Loss, double PlacedAccuracy);

    /// <summary>
    /// Trains <paramref name="model"/> in place. <paramref name="onEpochEnd"/> is invoked after each
    /// epoch (e.g. to checkpoint), so long CPU runs can be stopped early without losing progress.
    /// </summary>
    public void Train(TaikoStyleModel model, TaikoDataset dataset, Options options, Action<string>? log = null, Action<EpochResult>? onEpochEnd = null, Device? device = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(options);

        manual_seed(options.Seed); // seeds CPU and CUDA generators
        var rng = new Random(options.Seed);

        var dev = device ?? CPU;
        model.MoveTo(dev);

        using var classWeights = ClassWeights(dataset, model.Vocab, dev);
        var loss = nn.CrossEntropyLoss(weight: classWeights);
        var optimizer = optim.Adam(model.parameters(), lr: options.LearningRate);

        var f = dataset.FeatureCount;
        var batch = options.BatchSize;
        model.train();

        var totalBatches = (dataset.Windows.Count + batch - 1) / batch;
        var progressEvery = Math.Max(1, totalBatches / 10); // ~10 progress lines per epoch
        var clock = System.Diagnostics.Stopwatch.StartNew();

        for (var epoch = 1; epoch <= options.Epochs; epoch++)
        {
            var order = Enumerable.Range(0, dataset.Windows.Count).OrderBy(_ => rng.Next()).ToArray();
            var epochLoss = 0.0;
            long correct = 0, placed = 0;
            var batches = 0;
            var clipped = 0;

            for (var b = 0; b < order.Length; b += batch)
            {
                using IDisposable scope = NewDisposeScope();
                var n = Math.Min(batch, order.Length - b);
                var w = dataset.Windows[order[b]].Length;

                var (features, authors, targets, prevTokens) = Stack(dataset, order, b, n, w, f, model.Bos, dev);

                var logits = model.forward(features, authors, prevTokens); // [n,w,V]
                var flatLogits = logits.reshape(n * w, model.Vocab);
                var flatTargets = targets.reshape(n * w);

                var batchLoss = loss.forward(flatLogits, flatTargets);
                optimizer.zero_grad();
                batchLoss.backward();
                if (nn.utils.clip_grad_norm_(model.parameters(), options.MaxGradNorm) > options.MaxGradNorm)
                    clipped++;
                optimizer.step();

                epochLoss += batchLoss.item<float>();
                batches++;
                Accumulate(flatLogits, flatTargets, ref correct, ref placed);

                if (batches % progressEvery == 0 && batches < totalBatches)
                    log?.Invoke($"  epoch {epoch}/{options.Epochs}  batch {batches}/{totalBatches}  loss {epochLoss / batches:F4}");
            }

            var placedAcc = placed == 0 ? 0.0 : (double)correct / placed;
            log?.Invoke($"epoch {epoch,3}/{options.Epochs}  loss {epochLoss / batches:F4}  placed-acc {placedAcc:P1}  " +
                        $"clipped {(double)clipped / batches:P1}  ({clock.Elapsed.TotalSeconds:F0}s elapsed)");
            onEpochEnd?.Invoke(new EpochResult(epoch, epochLoss / batches, placedAcc));
        }
    }

    /// <summary>
    /// Stacks <paramref name="n"/> windows into batch tensors, including the teacher-forcing
    /// "previous token" input: <paramref name="bos"/> at each window's first tick, then
    /// the target tokens shifted right by one.
    /// </summary>
    private static (Tensor features, Tensor authors, Tensor targets, Tensor prevTokens) Stack(
        TaikoDataset dataset, int[] order, int b, int n, int w, int f, long bos, Device dev)
    {
        var featBuf = new float[n * w * f];
        var tokBuf = new long[n * w];
        var prevBuf = new long[n * w];
        var authBuf = new long[n];

        for (var i = 0; i < n; i++)
        {
            var win = dataset.Windows[order[b + i]];
            win.ReadFeatures(featBuf, i * w * f);
            for (var t = 0; t < w; t++)
            {
                tokBuf[i * w + t] = win.Tokens[t];
                prevBuf[i * w + t] = t == 0 ? bos : win.Tokens[t - 1];
            }
            authBuf[i] = win.AuthorId;
        }

        var features = tensor(featBuf).reshape(n, w, f).to(dev);
        var authors = tensor(authBuf).to(dev);
        var targets = tensor(tokBuf).reshape(n, w).to(dev);
        var prevTokens = tensor(prevBuf).reshape(n, w).to(dev);
        return (features, authors, targets, prevTokens);
    }

    /// <summary>
    /// Down-weights ONLY the dominant empty token; every placed token (hits, roll starts) keeps weight 1,
    /// so the model reproduces their <i>natural</i> relative rates — finishers stay rare. (Inverse-
    /// frequency over all classes instead up-weights the rarest token, i.e. finishers, into a flood.)
    /// The empty-token weight balances placed-vs-empty so the map isn't all rests nor a wall of notes.
    /// A roll's hold ticks are filler like empty ticks and get the same weight, so where a roll ends — a
    /// hold against the empty tick after it — is learned at its natural odds.
    /// </summary>
    private static Tensor ClassWeights(TaikoDataset dataset, int vocab, Device dev)
    {
        var counts = new double[vocab];
        foreach (var window in dataset.Windows)
            foreach (var token in window.Tokens)
                counts[token]++;

        var filler = counts[(int)TaikoToken.None];
        for (var v = 0; v < vocab; v++)
            if (TaikoTokens.IsHold((TaikoToken)v))
                filler += counts[v];
        var placed = counts.Sum() - filler;

        var weights = new float[vocab];
        Array.Fill(weights, 1.0f);
        var fillerWeight = (float)Math.Clamp(placed / Math.Max(1.0, filler), 0.2, 1.0);
        for (var v = 0; v < vocab; v++)
            if (v == (int)TaikoToken.None || TaikoTokens.IsHold((TaikoToken)v))
                weights[v] = fillerWeight;

        return tensor(weights).to(dev);
    }

    /// <summary>Counts correct predictions on placed target ticks (hits and roll starts — not empty or hold ticks), for a quick quality read.</summary>
    private static void Accumulate(Tensor flatLogits, Tensor flatTargets, ref long correct, ref long placed)
    {
        using var _ = no_grad();
        using var pred = flatLogits.argmax(dim: 1);
        using var placedMask = flatTargets.ne((long)TaikoToken.None).logical_and(flatTargets.lt((long)TaikoToken.RollHold));
        using var hit = pred.eq(flatTargets).logical_and(placedMask);
        correct += hit.sum().item<long>();
        placed += placedMask.sum().item<long>();
    }
}
