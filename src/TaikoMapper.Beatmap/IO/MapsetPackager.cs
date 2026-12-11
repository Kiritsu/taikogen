using System.IO.Compression;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Domain.Chart;

namespace TaikoMapper.Beatmap.IO;

/// <summary>One difficulty of a mapset: its name, its chart and its OD, HP and slider multiplier (null: osu!'s defaults).</summary>
public sealed record MapsetDifficulty(string Name, TaikoChart Chart, DifficultySettings? Settings = null);

/// <summary>
/// Writes a mapset as an <c>.osz</c> — the zip osu!lazer imports directly: the song's audio plus one
/// <c>.osu</c> per difficulty, all carrying the same metadata and pointing at the same audio file. Each
/// <c>.osu</c> is written by osu!'s own encoder (<see cref="BeatmapIo"/>).
/// </summary>
public static class MapsetPackager
{
    // Characters Windows forbids in file names; replaced so the archive extracts anywhere.
    private static readonly char[] Forbidden = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static void Write(string oszPath, string audioPath, MapsetMetadata metadata, IReadOnlyList<MapsetDifficulty> difficulties)
    {
        ArgumentException.ThrowIfNullOrEmpty(oszPath);
        ArgumentException.ThrowIfNullOrEmpty(audioPath);
        FileNamesOf(metadata, difficulties); // checks the names before an existing output file is overwritten

        using var audio = File.OpenRead(audioPath);
        using var output = File.Create(oszPath);
        Write(output, audio, Path.GetExtension(audioPath), metadata, difficulties);
    }

    /// <param name="destination">Receives the .osz; left open.</param>
    /// <param name="audio">The song's audio, copied as is.</param>
    /// <param name="audioExtension">The audio's extension (e.g. ".mp3"); the file is stored as <c>audio</c> + it.</param>
    /// <param name="metadata">Song and mapset metadata, shared by every difficulty.</param>
    /// <param name="difficulties">The difficulties; their names must be unique.</param>
    public static void Write(Stream destination, Stream audio, string audioExtension, MapsetMetadata metadata, IReadOnlyList<MapsetDifficulty> difficulties)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(audio);
        var fileNames = FileNamesOf(metadata, difficulties);

        var audioFileName = "audio" + (string.IsNullOrEmpty(audioExtension) || audioExtension.StartsWith('.') ? audioExtension : "." + audioExtension);

        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);

        var audioEntry = zip.CreateEntry(audioFileName, CompressionLevel.NoCompression); // already compressed
        using (var stream = audioEntry.Open())
            audio.CopyTo(stream);

        for (var i = 0; i < difficulties.Count; i++)
        {
            var beatmap = TaikoBeatmapBuilder.Build(difficulties[i].Chart, metadata, audioFileName, difficulties[i].Name, difficulties[i].Settings);
            using var writer = new StreamWriter(zip.CreateEntry(fileNames[i]).Open());
            writer.Write(BeatmapIo.Encode(beatmap));
        }
    }

    /// <summary>Each difficulty's .osu file name; throws when there are none or two would get the same name.</summary>
    private static string[] FileNamesOf(MapsetMetadata metadata, IReadOnlyList<MapsetDifficulty> difficulties)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(difficulties);
        if (difficulties.Count == 0)
            throw new ArgumentException("A mapset needs at least one difficulty.", nameof(difficulties));

        var fileNames = difficulties.Select(d => OsuFileName(metadata, d.Name)).ToArray();
        var clash = fileNames.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
            throw new ArgumentException($"Two difficulties would both be written as '{clash.Key}'; give them different names.", nameof(difficulties));
        return fileNames;
    }

    /// <summary>The usual osu! file name of a difficulty: "Artist - Title (Creator) [Difficulty].osu".</summary>
    public static string OsuFileName(MapsetMetadata metadata, string difficultyName)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return Sanitize($"{metadata.Artist} - {metadata.Title} ({metadata.Creator}) [{difficultyName}].osu");
    }

    /// <summary>Replaces characters that are not allowed in Windows file names.</summary>
    public static string Sanitize(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        var chars = fileName.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsControl(chars[i]) || Array.IndexOf(Forbidden, chars[i]) >= 0)
                chars[i] = '_';
        }
        return new string(chars);
    }
}
