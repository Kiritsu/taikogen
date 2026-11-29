using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace TaikoMapper.Web.Agents;

/// <summary>
/// Short-lived, single-use codes that link a PC to a browser's workspace: the page shows one, the agent sends it back
/// and gets its own token. Eight characters from an alphabet without look-alikes (0/O, 1/I/L), shown as XXXX-XXXX.
/// </summary>
public sealed class PairingCodes(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int Length = 8;

    private readonly ConcurrentDictionary<string, (string Workspace, DateTimeOffset Expires)> _codes = new();

    public (string Code, DateTimeOffset Expires) Create(string workspace)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspace);
        Prune();

        var expires = time.GetUtcNow() + Lifetime;
        string code;
        do
            code = new string(RandomNumberGenerator.GetItems<char>(Alphabet, Length));
        while (!_codes.TryAdd(code, (workspace, expires)));

        return ($"{code[..4]}-{code[4..]}", expires);
    }

    /// <summary>The workspace the code was made for, consuming it; null if it is unknown, used or expired.</summary>
    public string? Redeem(string? code)
    {
        var key = Normalize(code);
        if (key is null || !_codes.TryRemove(key, out var entry))
            return null;
        return entry.Expires > time.GetUtcNow() ? entry.Workspace : null;
    }

    private static string? Normalize(string? code)
    {
        if (code is null)
            return null;
        var key = new string([.. code.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);
        return key.Length == Length ? key : null;
    }

    private void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var (code, entry) in _codes)
        {
            if (entry.Expires <= now)
                _codes.TryRemove(code, out _);
        }
    }
}
