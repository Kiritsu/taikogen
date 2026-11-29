namespace TaikoMapper.Remote;

/// <summary>One difficulty to generate: its target star rating and, optionally, its name.</summary>
public sealed record DifficultySpec(string? Name, double Stars);

/// <summary>What the person asked for: the mapset's metadata and difficulties, and how to generate them.</summary>
/// <param name="Author">A mapper whose learned style to use; null for the generic style.</param>
public sealed record JobRequest(
    string Title,
    string Artist,
    string Creator,
    string Source,
    string Tags,
    IReadOnlyList<DifficultySpec> Difficulties,
    string? Author = null,
    int Seed = 0,
    double Temperature = 0.8);

/// <summary>A job handed to an agent. The song is downloaded from <see cref="Protocol.Routes.JobAudio"/>.</summary>
/// <param name="AudioExtension">The song's extension (".mp3", ".ogg"…), so the agent can decode it.</param>
public sealed record JobAssignment(string JobId, JobRequest Request, string AudioExtension);

/// <summary>What an agent tells the site about itself when it connects.</summary>
/// <param name="Name">The PC's name, shown on the page.</param>
/// <param name="Model">The model file it generates with.</param>
/// <param name="Authors">The mapper styles that model learned.</param>
public sealed record AgentInfo(int ProtocolVersion, string Name, string Version, string Model, IReadOnlyList<string> Authors);

/// <summary>Whether a workspace's PC is connected, and what it said about itself.</summary>
public sealed record AgentStatus(bool Online, AgentInfo? Agent, int PairedCount);

/// <summary>Where a job is.</summary>
public enum JobStage
{
    /// <summary>Waiting for the agent to pick it up.</summary>
    Queued,

    /// <summary>The agent is downloading the song.</summary>
    Downloading,

    /// <summary>Decoding and analysing the song (once per mapset).</summary>
    Analyzing,

    /// <summary>One attempt of a difficulty's search finished, with its star rating.</summary>
    Attempt,

    /// <summary>A difficulty is final.</summary>
    DifficultyDone,

    /// <summary>Writing the .osz.</summary>
    Packaging,

    /// <summary>Sending the .osz to the site.</summary>
    Uploading,

    /// <summary>The .osz can be downloaded.</summary>
    Done,

    Failed,
}

/// <summary>A step of a running job. Difficulty fields are set for <see cref="JobStage.Attempt"/> and <see cref="JobStage.DifficultyDone"/>.</summary>
public sealed record JobProgress(
    string JobId,
    JobStage Stage,
    int DifficultyIndex = -1,
    int DifficultyCount = 0,
    string? DifficultyName = null,
    int Attempt = 0,
    double StarRating = 0);

/// <summary>One finished difficulty.</summary>
/// <param name="Thinned">Notes were removed from the model's easiest output to reach an easy target.</param>
public sealed record DifficultyResult(string Name, double TargetStars, double StarRating, int Notes, bool Thinned);

/// <summary>A finished job: what each difficulty came out as, and how long it took on the agent.</summary>
public sealed record JobResult(string JobId, IReadOnlyList<DifficultyResult> Difficulties, double Seconds);

/// <summary>
/// The model the site hands to agents, so friends' PCs need no model of their own and pick up retrained ones.
/// <see cref="Version"/> is the SHA-256 (hex) of the files' contents, in order.
/// </summary>
public sealed record ModelInfo(string Version, IReadOnlyList<string> Files, long Bytes);

/// <summary>What the site offers to download (null when it doesn't host it).</summary>
public sealed record Downloads(DownloadInfo? Agent);

public sealed record DownloadInfo(long Bytes, DateTimeOffset Updated);

/// <summary>What the site accepts, checked on both ends.</summary>
public static class JobLimits
{
    public const int MaxDifficulties = 10;
    public const double MinStars = 0.5;
    public const double MaxStars = 15.0;
    public const int MaxTextLength = 200;
    public const long MaxAudioBytes = 64L * 1024 * 1024;
    public const long MaxResultBytes = 96L * 1024 * 1024;

    /// <summary>Song formats the mapper decodes.</summary>
    public static readonly IReadOnlySet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".ogg", ".wav" };

    /// <summary>What is wrong with a request, or null when it is fine.</summary>
    public static string? Problem(JobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Title))
            return "The song needs a title.";
        if (string.IsNullOrWhiteSpace(request.Artist))
            return "The song needs an artist.";
        if (string.IsNullOrWhiteSpace(request.Creator))
            return "The mapset needs a creator name.";
        foreach (var text in new[] { request.Title, request.Artist, request.Creator, request.Source, request.Tags, request.Author ?? "" })
        {
            if (text.Length > MaxTextLength)
                return $"Texts are limited to {MaxTextLength} characters.";
        }
        if (request.Difficulties is not { Count: > 0 } difficulties)
            return "Ask for at least one difficulty.";
        if (difficulties.Count > MaxDifficulties)
            return $"At most {MaxDifficulties} difficulties at a time.";
        foreach (var difficulty in difficulties)
        {
            if (!double.IsFinite(difficulty.Stars) || difficulty.Stars < MinStars || difficulty.Stars > MaxStars)
                return $"Star ratings must be between {MinStars} and {MaxStars}.";
            if (difficulty.Name is { Length: > MaxTextLength })
                return $"Difficulty names are limited to {MaxTextLength} characters.";
        }
        if (!double.IsFinite(request.Temperature) || request.Temperature is < 0.1 or > 2.0)
            return "The temperature must be between 0.1 and 2.";
        return null;
    }
}
