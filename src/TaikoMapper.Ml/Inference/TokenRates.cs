using TaikoMapper.Ml.Model;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// How much likelier generation makes each rare token than the model draws it, for one difficulty: drum-roll starts and
/// swell starts against their unsharpened probability, finishers against the temperature draw. Read from the model's
/// config at the difficulty's target stars (<see cref="ModelConfig.DrumRollRate"/> and the others), since each training
/// run lands on its own rates.
/// </summary>
public readonly record struct TokenRates(float DrumRoll, float Swell, float Finisher)
{
    /// <summary>The rates <paramref name="config"/> gives a difficulty targeting <paramref name="targetStars"/>.</summary>
    public static TokenRates For(ModelConfig config, double targetStars)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new TokenRates(
            RateAt.On(config.DrumRollRate, targetStars),
            RateAt.On(config.SwellRate, targetStars),
            RateAt.On(config.FinisherRate, targetStars));
    }
}
