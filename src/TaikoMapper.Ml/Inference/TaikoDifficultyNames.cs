using System.Globalization;
using TaikoMapper.Beatmap.IO;

namespace TaikoMapper.Ml.Inference;

/// <summary>
/// Names difficulties the way osu!taiko mapsets usually do — Kantan, Futsuu, Muzukashii, Oni, Inner Oni,
/// Ura Oni — from the target star rating, for requests that don't name themselves. The star boundaries
/// (2.0 / 2.7 / 4.0 / 5.3 / 6.5) follow the commonly used osu! difficulty bands — unverified (from general osu!
/// knowledge; no source was read for them) and a convention, not a rule.
/// </summary>
public static class TaikoDifficultyNames
{
    public static string ForStars(double stars) => stars switch
    {
        < 2.0 => "Kantan",
        < 2.7 => "Futsuu",
        < 4.0 => "Muzukashii",
        < 5.3 => "Oni",
        < 6.5 => "Inner Oni",
        _ => "Ura Oni",
    };

    /// <summary>
    /// The final name of every requested difficulty. Given names are kept; missing ones come from
    /// <see cref="ForStars"/>. Names become file names, so they must be unique: generated names that
    /// collide get their target appended ("Oni 4.5"), and a clash that remains is an error.
    /// </summary>
    public static string[] Resolve(IReadOnlyList<DifficultyRequest> requests)
    {
        ArgumentNullException.ThrowIfNull(requests);

        var names = new string[requests.Count];
        var generated = new bool[requests.Count];
        for (var i = 0; i < requests.Count; i++)
        {
            var given = requests[i].Name?.Trim();
            generated[i] = string.IsNullOrEmpty(given);
            names[i] = generated[i] ? ForStars(requests[i].TargetStars) : given!;
        }

        var uses = names
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < names.Length; i++)
        {
            if (generated[i] && uses[names[i]] > 1)
                names[i] = $"{names[i]} {requests[i].TargetStars.ToString("0.0#", CultureInfo.InvariantCulture)}";
        }

        // Compared as file names (what the .osz needs): case and characters Windows forbids don't tell names apart.
        var clash = names.GroupBy(MapsetPackager.Sanitize, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
            throw new ArgumentException($"The difficulty names {string.Join(" and ", clash.Select(n => $"'{n}'"))} clash; give each a different name or target.");

        return names;
    }
}
