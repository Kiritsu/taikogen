using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Domain.Chart;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// One generated difficulty: its chart, the official star rating it achieved, and how the difficulty search
/// got there — the model conditioning it settled on, the attempt that produced it, and, when the model's
/// easiest output was still too hard, how it was thinned (<see cref="NoteThinner"/>): the minimum gap
/// between notes (0 = none) and the note budget (null = none). <see cref="Settings"/> are the OD, HP and slider
/// multiplier it was rated with and is written with (<see cref="SettingsByStars"/>; null: osu!'s defaults).
/// </summary>
public sealed record GeneratedDifficulty(
    string Name,
    double TargetStars,
    TaikoChart Chart,
    double StarRating,
    double Conditioning,
    int Iterations,
    double MinGapMs = 0.0,
    int? MaxNotes = null,
    DifficultySettings? Settings = null)
{
    /// <summary>Whether notes were removed from the model's output to reach the target.</summary>
    public bool IsThinned => MinGapMs > 0 || MaxNotes is not null;
}
