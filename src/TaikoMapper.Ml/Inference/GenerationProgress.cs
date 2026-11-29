namespace TaikoMapper.Ml.Inference;

/// <summary>What generation is doing when a <see cref="GenerationProgress"/> is reported.</summary>
public enum GenerationStage
{
    /// <summary>Decoding and analysing the audio (once per mapset).</summary>
    Analyzing,

    /// <summary>One decode attempt of a difficulty finished and was rated.</summary>
    Attempt,

    /// <summary>A difficulty is final.</summary>
    DifficultyDone,
}

/// <summary>
/// A progress report from <see cref="StyleGenerator.GenerateMapset"/>, e.g. for a live view of a running job.
/// <see cref="DifficultyIndex"/> is -1 while analysing; <see cref="StarRating"/> is the official rating of the
/// attempt (or of the final chart).
/// </summary>
public sealed record GenerationProgress(
    GenerationStage Stage,
    int DifficultyIndex,
    int DifficultyCount,
    string? DifficultyName,
    int Attempt,
    double StarRating);
