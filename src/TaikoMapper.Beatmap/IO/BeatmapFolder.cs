using System.IO.Compression;
using osu.Game.Beatmaps;

namespace TaikoMapper.Beatmap.IO;

/// <summary>An osu!taiko map, the song it plays (a file on disk) and where it came from.</summary>
public sealed record FoundBeatmap(IBeatmap Beatmap, string AudioPath, string Source);

/// <summary>One song of a beatmap set and the taiko maps that play it.</summary>
public sealed record SongMaps(string AudioPath, IReadOnlyList<FoundBeatmap> Maps);

/// <summary>
/// Reads the osu!taiko maps of a folder (recursively) one beatmap set at a time, so memory and temporary disk stay
/// small however big the folder is (thousands of sets). A set is an <c>.osz</c> archive, read in place, or a folder
/// holding <c>.osu</c> files next to their songs. Each song is handed over while its file exists: a song from an
/// archive is extracted to a temporary file just for that, then deleted.
/// </summary>
public static class BeatmapFolder
{
    private const int TaikoRulesetId = 1;

    /// <summary>The beatmap sets under <paramref name="folder"/>: every .osz, and every folder holding .osu files. Nothing is read yet.</summary>
    public static IReadOnlyList<string> FindSets(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var sets = Directory.EnumerateFiles(folder, "*.osz", SearchOption.AllDirectories).ToList();
        sets.AddRange(Directory.EnumerateFiles(folder, "*.osu", SearchOption.AllDirectories)
            .Select(path => Path.GetDirectoryName(path) ?? ".")
            .Distinct(StringComparer.OrdinalIgnoreCase));
        sets.Sort(StringComparer.OrdinalIgnoreCase); // a stable order, so dataset ids are reproducible
        return sets;
    }

    /// <summary>
    /// Reads one set's taiko maps and calls <paramref name="visit"/> for each of its songs with the maps that play it.
    /// Unreadable maps are skipped; an unreadable archive throws (<see cref="InvalidDataException"/> or <see cref="IOException"/>).
    /// </summary>
    public static void ReadSet(string set, Action<SongMaps> visit)
    {
        ArgumentException.ThrowIfNullOrEmpty(set);
        ArgumentNullException.ThrowIfNull(visit);
        if (File.Exists(set) && set.EndsWith(".osz", StringComparison.OrdinalIgnoreCase))
            ReadArchive(set, visit);
        else
            ReadDirectory(set, visit);
    }

    private static void ReadDirectory(string directory, Action<SongMaps> visit)
    {
        var maps = new List<FoundBeatmap>();
        foreach (var osuPath in Directory.EnumerateFiles(directory, "*.osu", SearchOption.TopDirectoryOnly).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (TryDecode(() => File.OpenRead(osuPath)) is { } beatmap)
                maps.Add(new FoundBeatmap(beatmap, Path.Combine(directory, beatmap.Metadata.AudioFile), osuPath));
        }

        foreach (var song in maps.GroupBy(m => m.AudioPath, StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(song.Key))
                visit(new SongMaps(song.Key, [.. song]));
        }
    }

    private static void ReadArchive(string oszPath, Action<SongMaps> visit)
    {
        using var zip = ZipFile.OpenRead(oszPath);
        var maps = new List<(IBeatmap Beatmap, string Source)>();
        foreach (var entry in zip.Entries.Where(e => e.FullName.EndsWith(".osu", StringComparison.OrdinalIgnoreCase)).OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
        {
            if (TryDecode(entry.Open) is { } beatmap)
                maps.Add((beatmap, $"{Path.GetFileName(oszPath)}/{entry.FullName}"));
        }

        foreach (var song in maps.GroupBy(m => Normalize(m.Beatmap.Metadata.AudioFile), StringComparer.OrdinalIgnoreCase))
        {
            var audioEntry = zip.Entries.FirstOrDefault(e => string.Equals(Normalize(e.FullName), song.Key, StringComparison.OrdinalIgnoreCase));
            if (audioEntry is null)
                continue;

            // A temporary copy just while this song is used; only its extension is kept from the archive's name.
            var temp = Path.Combine(Path.GetTempPath(), "taikomapper-maps");
            Directory.CreateDirectory(temp);
            var audio = Path.Combine(temp, Guid.NewGuid().ToString("N") + Path.GetExtension(audioEntry.Name));
            try
            {
                audioEntry.ExtractToFile(audio);
                visit(new SongMaps(audio, [.. song.Select(m => new FoundBeatmap(m.Beatmap, audio, m.Source))]));
            }
            finally
            {
                File.Delete(audio);
            }
        }
    }

    /// <summary>The beatmap if it decodes and is a taiko map; null otherwise (unreadable maps are skipped).</summary>
    private static IBeatmap? TryDecode(Func<Stream> open)
    {
        try
        {
            using var stream = open();
            var beatmap = BeatmapIo.Decode(stream);
            return beatmap.BeatmapInfo.Ruleset.OnlineID == TaikoRulesetId ? beatmap : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static string Normalize(string path) => path.Replace('\\', '/');
}
