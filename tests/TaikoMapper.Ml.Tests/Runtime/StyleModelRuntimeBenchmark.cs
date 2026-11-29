using System.Diagnostics;
using NUnit.Framework;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Runtime;
using static TorchSharp.torch;

namespace TaikoMapper.Ml.Tests.Runtime;

/// <summary>
/// Times one decode pass of a typical song with TorchSharp and with the plain-C# runtime. Timing only, so it
/// never runs with the suite: <c>dotnet test --filter FullyQualifiedName~StyleModelRuntimeBenchmark</c>.
/// </summary>
[Explicit("Timing only")]
public class StyleModelRuntimeBenchmark
{
    // The trained model's dimensions, and a 3-minute song at 180 BPM on the 48-ticks-per-beat grid.
    private const int Features = 15;
    private const int Authors = 55;
    private const int Ticks = 25_920;

    [Test]
    public void Decode_one_song()
    {
        var path = Path.Combine(Path.GetTempPath(), $"taiko-bench-{Guid.NewGuid():N}.dat");
        try
        {
            manual_seed(1);
            using var model = new TaikoStyleModel(Features, Authors);
            model.eval();
            model.save(path);
            var runtime = StyleModelRuntime.Load(path);
            var decoder = runtime.CreateDecoder(runtime.StyleVector(0));
            var features = TorchReference.RandomFeatures(Ticks, Features, seed: 2);

            TorchReference.Decode(model, features[..500], 0, 0.8, 1); // warm-up
            decoder.Decode(features[..500], 0.8, 1);

            var torchTokens = Array.Empty<int>();
            var torchMs = Time(() => torchTokens = TorchReference.Decode(model, features, 0, 0.8, 1), repeats: 2);
            var managedTokens = Array.Empty<int>();
            var managedMs = Time(() => managedTokens = decoder.Decode(features, 0.8, 1), repeats: 5);
            var same = torchTokens.Zip(managedTokens).Count(p => p.First == p.Second);

            TestContext.Out.WriteLine($"{Ticks:N0} ticks, one decode pass:");
            TestContext.Out.WriteLine($"  TorchSharp (CPU) {torchMs,8:F0} ms  ({torchMs * 1000 / Ticks:F1} µs/tick)");
            TestContext.Out.WriteLine($"  plain C#         {managedMs,8:F0} ms  ({managedMs * 1000 / Ticks:F1} µs/tick)  → {torchMs / managedMs:F1}× faster");
            TestContext.Out.WriteLine($"  same tokens: {same:N0}/{Ticks:N0}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static double Time(Action run, int repeats)
    {
        var best = double.MaxValue;
        for (var i = 0; i < repeats; i++)
        {
            var clock = Stopwatch.StartNew();
            run();
            best = Math.Min(best, clock.Elapsed.TotalMilliseconds);
        }
        return best;
    }
}
