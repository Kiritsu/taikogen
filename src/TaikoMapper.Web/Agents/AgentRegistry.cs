using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using TaikoMapper.Remote;

namespace TaikoMapper.Web.Agents;

/// <summary>A PC paired with a workspace. Only the SHA-256 of its token is kept.</summary>
public sealed record PairedAgent(string Id, string Workspace, string Name, DateTimeOffset PairedAt, string TokenHash);

/// <summary>A connected agent: its hub connection and, once it said hello, what it is.</summary>
public sealed record OnlineAgent(string ConnectionId, string Workspace, string AgentId, DateTimeOffset ConnectedAt, Action Abort, AgentInfo? Info = null);

/// <summary>
/// The PCs paired with each workspace — saved to <c>agents.json</c> so pairings survive restarts — and which of them
/// are connected right now.
/// </summary>
public sealed class AgentRegistry
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly List<PairedAgent> _paired;
    private readonly ConcurrentDictionary<string, OnlineAgent> _online = new();

    public AgentRegistry(IOptions<StorageOptions> storage, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _path = Path.Combine(storage.Value.DataPath, "agents.json");
        _time = time;
        _paired = File.Exists(_path) ? JsonSerializer.Deserialize<List<PairedAgent>>(File.ReadAllText(_path)) ?? [] : [];
    }

    /// <summary>Pairs a new PC with <paramref name="workspace"/>; returns it and its token (shown once, never stored).</summary>
    public (PairedAgent Agent, string Token) Pair(string workspace, string name)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var agent = new PairedAgent(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), workspace, name, _time.GetUtcNow(), HashOf(token));
        lock (_gate)
        {
            _paired.Add(agent);
            Save();
        }
        return (agent, token);
    }

    public PairedAgent? Authenticate(string token)
    {
        var hash = HashOf(token);
        lock (_gate)
            return _paired.FirstOrDefault(a => a.TokenHash == hash);
    }

    public IReadOnlyList<PairedAgent> PairedWith(string workspace)
    {
        lock (_gate)
            return [.. _paired.Where(a => a.Workspace == workspace)];
    }

    /// <summary>Forgets a PC: its token stops working and its connection is dropped.</summary>
    public bool Unpair(string workspace, string agentId)
    {
        lock (_gate)
        {
            if (_paired.RemoveAll(a => a.Workspace == workspace && a.Id == agentId) == 0)
                return false;
            Save();
        }
        foreach (var online in _online.Values.Where(o => o.AgentId == agentId))
            online.Abort();
        return true;
    }

    public void Connected(string connectionId, string workspace, string agentId, Action abort) =>
        _online[connectionId] = new OnlineAgent(connectionId, workspace, agentId, _time.GetUtcNow(), abort);

    public void Hello(string connectionId, AgentInfo info)
    {
        if (_online.TryGetValue(connectionId, out var online))
            _online[connectionId] = online with { Info = info };
    }

    public void Disconnected(string connectionId) => _online.TryRemove(connectionId, out _);

    /// <summary>The workspace's most recently connected PC that said hello, if any.</summary>
    public OnlineAgent? OnlineFor(string workspace) =>
        _online.Values.Where(o => o.Workspace == workspace && o.Info is not null).MaxBy(o => o.ConnectedAt);

    public AgentStatus StatusOf(string workspace)
    {
        var online = OnlineFor(workspace);
        return new AgentStatus(online is not null, online?.Info, PairedWith(workspace).Count);
    }

    private static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private void Save()
    {
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_paired, Json));
        File.Move(temp, _path, overwrite: true);
    }
}
