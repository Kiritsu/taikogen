using System.Text.Json;
using NUnit.Framework;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Representation;

namespace TaikoMapper.Ml.Tests.Model;

/// <summary>Each model's drum-roll, swell and finisher rates: kept in its config sidecar, model-v4's when it says none.</summary>
public class TokenRateConfigTests
{
    private const string ConfigWithoutRates =
        """{"FeatureCount":15,"TicksPerBeat":48,"DModel":8,"DHidden":8,"Layers":1,"Authors":{"a":0},"FeatureNames":["x"],"Vocab":10}""";

    private static ModelConfig Load(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"taiko-rates-{Guid.NewGuid():N}.dat");
        File.WriteAllText(path + ".json", json);
        try
        {
            return StyleModelIo.LoadConfig(path);
        }
        finally
        {
            File.Delete(path + ".json");
        }
    }

    [Test]
    public void A_config_that_names_no_rates_gets_model_v4s_at_every_difficulty()
    {
        var config = Load(ConfigWithoutRates);

        Assert.Multiple(() =>
        {
            foreach (var stars in new[] { 1.0, 4.5, 9.0 })
                Assert.That(TokenRates.For(config, stars), Is.EqualTo(new TokenRates(TaikoTokens.DrumRollDamping, TaikoTokens.SwellBoost, 1f)));
        });
    }

    [Test]
    public void Rate_curves_survive_the_sidecar()
    {
        var config = Load(ConfigWithoutRates) with
        {
            DrumRollRate = [new(2.5, 1.5f), new(6.0, 1.25f)],
            SwellRate = [new(4.5, 0.9f)],
            FinisherRate = [new(2.5, 0.4f), new(4.5, 0.7f), new(6.0, 1.1f)],
        };

        var again = Load(JsonSerializer.Serialize(config));

        Assert.Multiple(() =>
        {
            Assert.That(again.DrumRollRate, Is.EqualTo(config.DrumRollRate));
            Assert.That(again.SwellRate, Is.EqualTo(config.SwellRate));
            Assert.That(again.FinisherRate, Is.EqualTo(config.FinisherRate));
            Assert.That(TokenRates.For(again, 2.5), Is.EqualTo(new TokenRates(1.5f, 0.9f, 0.4f)));
        });
    }

    [Test]
    public void A_curve_of_one_point_is_that_factor_everywhere()
    {
        RateAt[] curve = [new(4.0, 0.45f)];

        Assert.Multiple(() =>
        {
            Assert.That(RateAt.On(curve, 0.0), Is.EqualTo(0.45f));
            Assert.That(RateAt.On(curve, 4.0), Is.EqualTo(0.45f));
            Assert.That(RateAt.On(curve, 10.0), Is.EqualTo(0.45f));
        });
    }

    [Test]
    public void A_curve_is_log_linear_between_its_points_and_flat_beyond_them()
    {
        RateAt[] curve = [new(6.5, 2f), new(2.5, 0.5f)]; // in any order

        Assert.Multiple(() =>
        {
            Assert.That(RateAt.On(curve, 1.0), Is.EqualTo(0.5f));
            Assert.That(RateAt.On(curve, 8.0), Is.EqualTo(2f));
            Assert.That(RateAt.On(curve, 4.5), Is.EqualTo(1f).Within(1e-6f), "halfway: the geometric mean");
            Assert.That(RateAt.On(curve, 3.5), Is.EqualTo(MathF.Sqrt(0.5f)).Within(1e-6f), "a quarter of the way: half the log step");
        });
    }

    [Test]
    public void A_curve_needs_points_with_positive_factors()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidDataException>(() => RateAt.On([], 3.0));
            Assert.Throws<InvalidDataException>(() => RateAt.On([new(3.0, 0f)], 3.0));
            Assert.Throws<InvalidDataException>(() => RateAt.On([new(double.NaN, 1f)], 3.0));
        });
    }

    [Test]
    public void The_draws_weights_and_scales_follow_the_rates()
    {
        var v4 = TaikoTokens.UnsharpenedWeights(TaikoTokens.Count, 0.2f);
        var given = TaikoTokens.UnsharpenedWeights(TaikoTokens.Count, 0.2f, drumRollRate: 2f, swellRate: 0.5f);
        var finishers = TaikoTokens.SharpenedScales(TaikoTokens.Count, 0.5f)!;

        Assert.Multiple(() =>
        {
            Assert.That(v4, Is.EqualTo(TaikoTokens.UnsharpenedWeights(TaikoTokens.Count, 0.2f, TaikoTokens.DrumRollDamping, TaikoTokens.SwellBoost)));
            Assert.That(given[(int)TaikoToken.DrumRoll], Is.EqualTo(0.5f));
            Assert.That(given[(int)TaikoToken.LargeDrumRoll], Is.EqualTo(0.5f));
            Assert.That(given[(int)TaikoToken.Swell], Is.EqualTo(2f));
            Assert.That(given[(int)TaikoToken.None], Is.EqualTo(v4[(int)TaikoToken.None]));

            Assert.That(TaikoTokens.SharpenedScales(TaikoTokens.Count, 1f), Is.Null, "a rate of 1 leaves the draw alone");
            Assert.That(finishers[(int)TaikoToken.LargeDon], Is.EqualTo(0.5f));
            Assert.That(finishers[(int)TaikoToken.LargeKat], Is.EqualTo(0.5f));
            Assert.That(finishers.Where((_, i) => i is not ((int)TaikoToken.LargeDon or (int)TaikoToken.LargeKat)), Is.All.EqualTo(1f));
        });
    }
}
