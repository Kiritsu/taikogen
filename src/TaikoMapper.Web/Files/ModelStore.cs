using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using TaikoMapper.Remote;

namespace TaikoMapper.Web.Files;

/// <summary>
/// The trained model agents generate with, kept on the site (<c>{data}/model/model.dat</c> + <c>model.dat.json</c>,
/// copied there by whoever runs the site) so friends' PCs get it — and every retrained one — by themselves. The site never runs it.
/// Its version is the SHA-256 of both files, recomputed only when they change.
/// </summary>
public sealed class ModelStore(IOptions<StorageOptions> storage)
{
    public static readonly IReadOnlyList<string> Files = ["model.dat", "model.dat.json"];

    private readonly Lock _gate = new();
    private (string Stamp, ModelInfo Info)? _cached;

    private string Folder => Path.Combine(storage.Value.DataPath, "model");

    /// <summary>The model on the site, or null when it has none.</summary>
    public ModelInfo? Current()
    {
        var files = Files.Select(name => new FileInfo(Path.Combine(Folder, name))).ToArray();
        if (files.Any(f => !f.Exists))
            return null;

        var stamp = string.Join('|', files.Select(f => $"{f.Length}:{f.LastWriteTimeUtc.Ticks}"));
        lock (_gate)
        {
            if (_cached is { } cached && cached.Stamp == stamp)
                return cached.Info;

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in files)
                hash.AppendData(File.ReadAllBytes(file.FullName));
            var info = new ModelInfo(Convert.ToHexStringLower(hash.GetHashAndReset()), Files, files.Sum(f => f.Length));
            _cached = (stamp, info);
            return info;
        }
    }

    /// <summary>The path of one of the model's files, or null if the name isn't one of them or it's missing.</summary>
    public string? PathOf(string file)
    {
        if (!Files.Contains(file))
            return null;
        var path = Path.Combine(Folder, file);
        return File.Exists(path) ? path : null;
    }
}

/// <summary>Programs the site hands out: the agent for Windows (<c>{data}/downloads/taikomapper-agent.exe</c>, copied there by whoever runs the site).</summary>
public sealed class DownloadStore(IOptions<StorageOptions> storage)
{
    public const string AgentFileName = "taikomapper-agent.exe";

    public string AgentPath => Path.Combine(storage.Value.DataPath, "downloads", AgentFileName);

    public Downloads Current()
    {
        var agent = new FileInfo(AgentPath);
        return new Downloads(agent.Exists ? new DownloadInfo(agent.Length, agent.LastWriteTimeUtc) : null);
    }
}
