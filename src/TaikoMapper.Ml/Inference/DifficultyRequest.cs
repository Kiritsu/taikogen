namespace TaikoMapper.Ml.Inference;

/// <summary>
/// One difficulty to generate: its target official star rating and, optionally, its name. Without a name
/// it gets the conventional taiko name for its target (see <see cref="TaikoDifficultyNames"/>).
/// </summary>
public sealed record DifficultyRequest(double TargetStars, string? Name = null);
