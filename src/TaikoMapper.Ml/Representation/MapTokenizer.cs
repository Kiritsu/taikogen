using TaikoMapper.Domain.Chart;

namespace TaikoMapper.Ml.Representation;

/// <summary>
/// Converts between a placed <see cref="TaikoChart"/> and the per-tick
/// <see cref="TokenizedMap"/> the model consumes and produces — the same grid the rest of the
/// system uses, expressed as a token sequence.
/// </summary>
/// <remarks>
/// Encoding snaps each note to the nearest grid tick; decoding places a note at each
/// non-empty tick's time. Because every divisor the placer uses (1/1, 1/2, 1/3, 1/4, 1/6,
/// 1/8, 1/12, 1/16) lands on an integer tick at <see cref="DefaultTicksPerBeat"/>, a chart
/// already on the grid round-trips losslessly (<c>Decode(Encode(chart)) == chart</c>).
/// </remarks>
public sealed class MapTokenizer
{
    /// <summary>Default grid resolution. 48 = LCM that puts 1/1…1/16 (incl. 1/3, 1/6, 1/12) on integer ticks.</summary>
    public const int DefaultTicksPerBeat = 48;

    private readonly int _ticksPerBeat;

    public MapTokenizer(int ticksPerBeat = DefaultTicksPerBeat)
    {
        if (ticksPerBeat <= 0)
            throw new ArgumentOutOfRangeException(nameof(ticksPerBeat), ticksPerBeat, "Ticks per beat must be positive.");
        _ticksPerBeat = ticksPerBeat;
    }

    /// <summary>
    /// Encodes a chart into a token sequence from beat 0 to its last note or roll end. A roll becomes its start
    /// token on the tick it starts and a hold on every tick up to the one it ends on. A roll shorter than an eighth
    /// of a beat is left out (those are mapping tricks: a run of 1-pixel sliders, not something to play), and so
    /// is the part of a roll that would cover a note.
    /// </summary>
    public TokenizedMap Encode(TaikoChart chart, string authorId)
    {
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentException.ThrowIfNullOrEmpty(authorId);

        var lastEventMs = double.NegativeInfinity;
        foreach (var note in chart.Notes)
            lastEventMs = Math.Max(lastEventMs, note.TimeMs);
        foreach (var roll in chart.Rolls)
            lastEventMs = Math.Max(lastEventMs, roll.EndMs);

        var grid = TokenGrid.Build(chart.Segments, _ticksPerBeat, lastEventMs);
        var tokens = new TaikoToken[grid.Count]; // all None; empty when there are no notes
        foreach (var note in chart.Notes)
        {
            var tick = grid.TickOfTime(note.TimeMs);
            if (tick >= 0 && tick < tokens.Length)
                tokens[tick] = TokenFor(note);
        }

        var minRollTicks = Math.Max(1, _ticksPerBeat / 8);
        foreach (var roll in chart.Rolls)
        {
            var start = grid.TickOfTime(roll.StartMs);
            var end = Math.Min(grid.TickOfTime(roll.EndMs), tokens.Length - 1);
            if (start < 0 || end - start < minRollTicks || tokens[start] != TaikoToken.None)
                continue;

            var last = start;
            while (last < end && tokens[last + 1] == TaikoToken.None)
                last++;
            if (last - start < minRollTicks)
                continue;

            var startToken = roll.Kind == RollKind.Swell ? TaikoToken.Swell
                : roll.IsStrong ? TaikoToken.LargeDrumRoll : TaikoToken.DrumRoll;
            tokens[start] = startToken;
            for (var t = start + 1; t <= last; t++)
                tokens[t] = TaikoTokens.HoldOf(startToken);
        }

        return new TokenizedMap(authorId, chart.Segments, _ticksPerBeat, grid.SegmentCounts, tokens);
    }

    /// <summary>
    /// Decodes a token sequence back into a chart: a note at each hit token's tick, a roll from each start token's
    /// tick to the last of the hold tokens right after it. A start with no hold after it, or a hold without a
    /// start, is ignored.
    /// </summary>
    public TaikoChart Decode(TokenizedMap map)
    {
        ArgumentNullException.ThrowIfNull(map);

        var grid = map.Grid();
        var notes = new List<NoteEvent>(map.NoteCount);
        var rolls = new List<RollEvent>();
        for (var tick = 0; tick < map.Tokens.Count; tick++)
        {
            var token = map.Tokens[tick];
            if (TaikoTokens.IsHit(token))
            {
                notes.Add(NoteFor(token, Math.Round(grid.TimeMsOf(tick))));
                continue;
            }
            if (!TaikoTokens.IsRollStart(token))
                continue;

            var hold = TaikoTokens.HoldOf(token);
            var last = tick;
            while (last + 1 < map.Tokens.Count && map.Tokens[last + 1] == hold)
                last++;
            if (last == tick)
                continue;

            var kind = token == TaikoToken.Swell ? RollKind.Swell : RollKind.DrumRoll;
            rolls.Add(new RollEvent(Math.Round(grid.TimeMsOf(tick)), Math.Round(grid.TimeMsOf(last)), kind, token == TaikoToken.LargeDrumRoll));
            tick = last;
        }

        return new TaikoChart(map.Segments, notes, rolls);
    }

    private static TaikoToken TokenFor(NoteEvent note) =>
        note.IsFinisher
            ? (note.Color == TaikoColor.Don ? TaikoToken.LargeDon : TaikoToken.LargeKat)
            : (note.Color == TaikoColor.Don ? TaikoToken.Don : TaikoToken.Kat);

    private static NoteEvent NoteFor(TaikoToken token, double timeMs) => token switch
    {
        TaikoToken.Don => new NoteEvent(timeMs, TaikoColor.Don),
        TaikoToken.Kat => new NoteEvent(timeMs, TaikoColor.Kat),
        TaikoToken.LargeDon => new NoteEvent(timeMs, TaikoColor.Don, IsFinisher: true),
        TaikoToken.LargeKat => new NoteEvent(timeMs, TaikoColor.Kat, IsFinisher: true),
        _ => throw new ArgumentOutOfRangeException(nameof(token), token, "Not a note token."),
    };
}
