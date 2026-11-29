using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent;

/// <summary>
/// Keeps a copy of the site's model on this PC (<c>%LOCALAPPDATA%/TaikoMapper/models/&lt;version&gt;</c>): downloads it
/// when the site's version changes, checks the download against that version (SHA-256 of the files), and removes
/// older copies. So friends never handle model files, and get retrained models by themselves.
/// </summary>
public sealed class ModelSync(HttpClient http, string cacheRoot)
{
    public static string DefaultCacheRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaikoMapper", "models");

    /// <summary>The local path of the site's current <c>model.dat</c> (downloaded first if needed) and its version.</summary>
    public async Task<(string WeightsPath, string Version)> EnsureAsync(Action<string> log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        using var response = await http.GetAsync(Protocol.Routes.Model, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new InvalidOperationException("The site has no model yet: ask its owner, or run the agent with --model path/to/model.dat.");
        response.EnsureSuccessStatusCode();

        var info = await response.Content.ReadFromJsonAsync<ModelInfo>(cancellationToken)
                   ?? throw new InvalidDataException("The site sent no model description.");
        if (info.Version.Length != 64 || !info.Version.All(char.IsAsciiHexDigitLower) || info.Files.Count == 0
            || info.Files.Any(f => f.Length == 0 || f != Path.GetFileName(f)))
            throw new InvalidDataException("The site described its model in a way this agent doesn't understand.");

        Directory.CreateDirectory(cacheRoot);
        var folder = Path.Combine(cacheRoot, info.Version[..16]);
        if (!info.Files.All(f => File.Exists(Path.Combine(folder, f))))
        {
            log($"Downloading the site's model ({info.Bytes / 1024.0:F0} KB)…");
            await DownloadAsync(info, folder, cancellationToken);
        }

        foreach (var old in Directory.GetDirectories(cacheRoot).Where(d => !string.Equals(d, folder, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Directory.Delete(old, recursive: true);
            }
            catch (IOException)
            {
                // Another agent may be reading it; it goes next time.
            }
        }

        return (Path.Combine(folder, info.Files[0]), info.Version);
    }

    private async Task DownloadAsync(ModelInfo info, string folder, CancellationToken cancellationToken)
    {
        var staging = folder + ".part";
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in info.Files)
        {
            var bytes = await http.GetByteArrayAsync(Protocol.Routes.ModelFile(file), cancellationToken);
            hash.AppendData(bytes);
            await File.WriteAllBytesAsync(Path.Combine(staging, file), bytes, cancellationToken);
        }

        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != info.Version)
        {
            Directory.Delete(staging, recursive: true);
            throw new InvalidDataException("The downloaded model doesn't match the site's version: try again.");
        }

        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.Move(staging, folder);
    }
}
