namespace TaikoMapper.Ml.Inference;

/// <summary>Settings shared by every difficulty of a generated mapset.</summary>
/// <param name="Bpm">Overrides the detected tempo (null = detect).</param>
/// <param name="Offset">Overrides the detected offset in ms (null = detect).</param>
/// <param name="Temperature">Sampling temperature: lower is cleaner, higher is more varied.</param>
/// <param name="Seed">RNG seed; generation is deterministic given it. Every difficulty uses the same seed.</param>
/// <param name="Tolerance">How close (in stars) the difficulty search must get to stop early.</param>
/// <param name="MaxIterations">Most decode attempts per difficulty in the difficulty search.</param>
/// <param name="Dynamics">
/// How strongly the map follows the song's loud and quiet sections: each tick's difficulty conditioning is scaled
/// by e^(Dynamics × its section loudness score), a z-score over the song clipped to ±2. 0 conditions every tick
/// alike, as in training, which left maps flatter than human ones. Measured on 79 songs against the human map at
/// the same star rating: the note density of 4-bar windows varied by 0.195 (coefficient of variation) at 0 and
/// 0.307 at 0.35, against the human's 0.318, and followed the human's sections more closely (correlation 0.30 →
/// 0.56), with star ratings as accurate.
/// </param>
/// <param name="Bursts">
/// More quarter-beat bursts (above 0, up to 1) or fewer (below 0, down to −1) than the model plays: the share of the
/// candidate quarter off-beats filled, or of the notes on them removed, where the model found them likeliest
/// (<see cref="BurstFiller"/>). 0 leaves the model's own. The star search still hits the target, so more bursts come
/// with fewer notes elsewhere, and each difficulty keeps the share of finishers it has without the setting
/// (<see cref="FinisherShare"/>; it is searched both ways).
/// </param>
/// <param name="BreakStreams">
/// Whether runs of notes longer than a human map of the target rating plays are cut into shorter ones
/// (<see cref="StreamBreaker"/>, <see cref="StreamLimits.For"/>).
/// </param>
public sealed record GenerationOptions(
    double? Bpm = null,
    double? Offset = null,
    double Temperature = 0.8,
    int Seed = 0,
    double Tolerance = 0.25,
    int MaxIterations = 6,
    double Dynamics = 0.35,
    bool BreakStreams = true,
    double Bursts = 0.0);
