using System.Globalization;
using TaikoMapper.Ml.Inference;

namespace TaikoMapper.Cli.Support;

/// <summary>
/// Parses generate's <c>--difficulty</c> value: one target ("5.2") or a comma-separated list where each item
/// is a target or <c>name=target</c> ("Futsuu=2.5, Oni=4.8, 6"). Unnamed items get the conventional taiko
/// name for their target.
/// </summary>
internal static class DifficultyList
{
    public static IReadOnlyList<DifficultyRequest> Parse(string spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var items = spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (items.Length == 0)
            throw new ArgumentException("--difficulty needs at least one star rating, e.g. 4.8 or \"Futsuu=2.5,Oni=4.8\".");

        var requests = new List<DifficultyRequest>(items.Length);
        foreach (var item in items)
        {
            var eq = item.LastIndexOf('=');
            var name = eq >= 0 ? item[..eq].Trim() : null;
            var stars = eq >= 0 ? item[(eq + 1)..].Trim() : item;

            if (name is { Length: 0 })
                throw new ArgumentException($"--difficulty: '{item}' has an '=' but no name before it.");
            if (!double.TryParse(stars, NumberStyles.Float, CultureInfo.InvariantCulture, out var target) || !double.IsFinite(target) || target <= 0)
                throw new ArgumentException($"--difficulty: '{item}' is not a star rating (expected e.g. 4.8 or Oni=4.8).");

            requests.Add(new DifficultyRequest(target, name));
        }
        return requests;
    }
}
