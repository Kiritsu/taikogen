using System.Collections.Concurrent;

namespace TaikoMapper.Web.Access;

/// <summary>
/// Slows down guessing (passwords, pairing codes): after a few failures from a client within a window it is refused
/// until they age out, and after many failures from anyone, everyone is (a ceiling however many addresses guess).
/// </summary>
public abstract class FailureThrottle(TimeProvider time, int maxFailures, int maxGlobalFailures, TimeSpan window)
{
    private const string Global = "*";
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _failures = new();

    /// <summary>How long the client must wait, or null when it may try.</summary>
    public TimeSpan? Blocked(HttpContext context) =>
        Wait(ClientOf(context), maxFailures) ?? Wait(Global, maxGlobalFailures);

    public void Failed(HttpContext context)
    {
        Add(ClientOf(context));
        Add(Global);
    }

    public void Succeeded(HttpContext context) => _failures.TryRemove(ClientOf(context), out _);

    /// <summary>The client: the connection's address.</summary>
    public static string ClientOf(HttpContext context) => context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private TimeSpan? Wait(string key, int max)
    {
        if (!_failures.TryGetValue(key, out var failures))
            return null;
        lock (failures)
        {
            Trim(failures);
            return failures.Count < max ? null : failures.Peek() + window - time.GetUtcNow();
        }
    }

    private void Add(string key)
    {
        var failures = _failures.GetOrAdd(key, _ => new Queue<DateTimeOffset>());
        lock (failures)
        {
            Trim(failures);
            failures.Enqueue(time.GetUtcNow());
        }
    }

    private void Trim(Queue<DateTimeOffset> failures)
    {
        var cutoff = time.GetUtcNow() - window;
        while (failures.Count > 0 && failures.Peek() < cutoff)
            failures.Dequeue();
    }
}

/// <summary>Sign-in attempts: 5 per client and 30 overall per 15 minutes.</summary>
public sealed class LoginThrottle(TimeProvider time) : FailureThrottle(time, 5, 30, TimeSpan.FromMinutes(15));

/// <summary>Pairing-code attempts: 10 per client and 50 overall per 15 minutes.</summary>
public sealed class PairingThrottle(TimeProvider time) : FailureThrottle(time, 10, 50, TimeSpan.FromMinutes(15));
