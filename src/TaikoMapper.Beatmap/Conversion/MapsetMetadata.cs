namespace TaikoMapper.Beatmap.Conversion;

/// <summary>The song and mapset metadata written into every difficulty's <c>.osu</c>.</summary>
/// <param name="Title">Song title.</param>
/// <param name="Artist">Song artist.</param>
/// <param name="Creator">The mapset's creator (mapper) name.</param>
/// <param name="Source">Where the song comes from (game, anime…), optional.</param>
/// <param name="Tags">Space-separated search tags, optional.</param>
public sealed record MapsetMetadata(
    string Title,
    string Artist,
    string Creator,
    string Source = "",
    string Tags = "");
