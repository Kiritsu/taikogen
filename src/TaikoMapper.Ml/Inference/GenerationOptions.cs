namespace TaikoMapper.Ml.Inference;

/// <summary>Settings shared by every difficulty of a generated mapset.</summary>
/// <param name="Bpm">Overrides the detected tempo (null = detect).</param>
/// <param name="Offset">Overrides the detected offset in ms (null = detect).</param>
/// <param name="Temperature">Sampling temperature: lower is cleaner, higher is more varied.</param>
/// <param name="Seed">RNG seed; generation is deterministic given it. Every difficulty uses the same seed.</param>
/// <param name="Tolerance">How close (in stars) the difficulty search must get to stop early.</param>
/// <param name="MaxIterations">Most decode attempts per difficulty in the difficulty search.</param>
public sealed record GenerationOptions(
    double? Bpm = null,
    double? Offset = null,
    double Temperature = 0.8,
    int Seed = 0,
    double Tolerance = 0.25,
    int MaxIterations = 6);
