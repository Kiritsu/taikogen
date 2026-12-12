using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent;

/// <summary>
/// Keeps a friend's agent the one the site hands out: when the site's agent (its SHA-256) isn't this one, downloads it
/// next to this one (<c>taikomapper-agent.exe.new</c>), checks it against that hash and hands over to it: it waits for
/// this one to end, copies itself over it and starts it with the same options, in the same window. Only the published
/// agent (one .exe) updates itself: run from a build, it never does.
/// </summary>
/// <remarks>
/// A running agent's file is never moved: a single-file program keeps reading its own file (assemblies, resources)
/// after it starts, and one whose file was renamed under it fails as soon as it needs something more from it.
/// </remarks>
public sealed class AgentUpdate(HttpClient http, string exePath)
{
    /// <summary>Starts the handover's second half (not for people): <c>--replace &lt;agent&gt; &lt;process id&gt; [options]</c>.</summary>
    public const string ReplaceOption = "--replace";

    private const string NewSuffix = ".new";

    private string? _ownHash;

    /// <summary>This program's file when it runs as the published .exe; null when run from a build (dotnet run, tests).</summary>
    public static string? PublishedPath =>
        string.IsNullOrEmpty(typeof(AgentUpdate).Assembly.Location) ? Environment.ProcessPath : null;

    /// <summary>The SHA-256 (hex) of this agent's file.</summary>
    public string OwnHash => _ownHash ??= HashOf(exePath);

    /// <summary>
    /// Downloads the site's agent next to this one when it isn't this one, and returns the download's path; null when
    /// this one is the site's, or the site hands out none. A download that doesn't match the site's hash is refused.
    /// </summary>
    public async Task<string?> DownloadAsync(Action<string> log, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(log);
        using var response = await http.GetAsync(Protocol.Routes.Release, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();

        var release = await response.Content.ReadFromJsonAsync<AgentRelease>(cancellationToken);
        if (release is null || release.Sha256.Length != 64 || !release.Sha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("The site described its agent in a way this agent doesn't understand.");
        if (release.Sha256 == OwnHash)
            return null;

        log($"The website has another agent: downloading it ({release.Bytes / 1024.0 / 1024.0:F0} MB)…");
        var staged = exePath + NewSuffix;
        await using (var source = await http.GetStreamAsync(Protocol.Routes.ReleaseFile, cancellationToken))
        await using (var target = File.Create(staged))
            await source.CopyToAsync(target, cancellationToken);

        if (HashOf(staged) != release.Sha256)
        {
            File.Delete(staged);
            throw new InvalidDataException("the download doesn't match the website's agent");
        }
        return staged;
    }

    /// <summary>
    /// Starts the downloaded agent to take this one's place once this one ends (<see cref="Replace"/>), then to run
    /// with <paramref name="args"/>. This one should end right after.
    /// </summary>
    public void HandOver(string staged, IReadOnlyList<string> args)
    {
        ArgumentException.ThrowIfNullOrEmpty(staged);
        Start(staged, [ReplaceOption, exePath, Environment.ProcessId.ToString(CultureInfo.InvariantCulture), .. args]);
    }

    /// <summary>
    /// The handover's second half, run by the downloaded agent (<paramref name="source"/>): waits for the old one
    /// (<paramref name="oldProcessId"/>) to end, then copies itself over it (<paramref name="target"/>).
    /// </summary>
    public static void Replace(string source, string target, int oldProcessId, TimeSpan wait)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(target);
        try
        {
            using var old = Process.GetProcessById(oldProcessId);
            if (!old.WaitForExit(wait))
                throw new TimeoutException("the old agent is still running");
        }
        catch (ArgumentException)
        {
            // Already ended.
        }

        // Its file may stay locked a moment after it ends (an antivirus looking at it): a few tries.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20)
            {
                Thread.Sleep(250);
            }
        }
    }

    /// <summary>Starts an agent in this window, with <paramref name="args"/>.</summary>
    public static void Start(string exe, IReadOnlyList<string> args)
    {
        var start = new ProcessStartInfo(exe) { UseShellExecute = false };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        using var _ = Process.Start(start) ?? throw new InvalidOperationException("it didn't start");
    }

    /// <summary>Removes the download an earlier update left next to the agent (once it has ended: else next time).</summary>
    public static void CleanUp(string exePath)
    {
        try
        {
            File.Delete(exePath + NewSuffix);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Still running (it just handed over): it goes next time.
        }
    }

    /// <summary>
    /// The options to start the new agent with: this one's, without the pairing code (it was used, and the pairing is
    /// saved), and saying whether this one had the window to itself (the new one shares it until this one ends).
    /// </summary>
    public static IReadOnlyList<string> RestartArguments(IReadOnlyList<string> args, bool ownWindow)
    {
        ArgumentNullException.ThrowIfNull(args);
        var kept = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--pair")
            {
                i++;
                continue;
            }
            if (args[i] != AgentOptions.OwnWindow)
                kept.Add(args[i]);
        }
        if (ownWindow)
            kept.Add(AgentOptions.OwnWindow);
        return kept;
    }

    /// <summary>The SHA-256 (hex) of a file.</summary>
    public static string HashOf(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
