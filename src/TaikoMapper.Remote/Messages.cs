namespace TaikoMapper.Remote;

/// <summary>One difficulty to generate: its target star rating and, optionally, its name.</summary>
public sealed record DifficultySpec(string? Name, double Stars);

/// <summary>What the person asked for: the mapset's metadata and difficulties, and how to generate them.</summary>
/// <param name="Author">A mapper whose learned style to use; null for the generic style.</param>
/// <param name="Bpm">The tempo the person set by hand, or null to detect it. Without an offset, the song's drift is still detected.</param>
/// <param name="OffsetMs">Where the first beat is, in milliseconds from the start of the song, set by hand, or null to detect it. An offset pins a single timing section.</param>
/// <param name="Bursts">More quarter-beat bursts than the model plays (above 0, up to 1) or fewer (below 0, down to −1);
/// 0 plays the model's own.</param>
/// <param name="SongUrl">A link to the song (a YouTube video) for the agent to fetch, instead of a song sent with the
/// job; then an empty <see cref="Title"/> or <see cref="Artist"/> is taken from the video (<see cref="JobProgress.Title"/>).</param>
public sealed record JobRequest(
    string Title,
    string Artist,
    string Creator,
    string Source,
    string Tags,
    IReadOnlyList<DifficultySpec> Difficulties,
    string? Author = null,
    int Seed = 0,
    double Temperature = 0.8,
    double? Bpm = null,
    double? OffsetMs = null,
    string? SongUrl = null,
    double Bursts = 0.0);

/// <summary>
/// A job handed to an agent. The song is downloaded from <see cref="Protocol.Routes.JobAudio"/> — or, for a job with a
/// <see cref="JobRequest.SongUrl"/>, fetched from that link by the agent (as an .mp3).
/// </summary>
/// <param name="AudioExtension">The song's extension (".mp3", ".ogg"…), so the agent can decode it.</param>
public sealed record JobAssignment(string JobId, JobRequest Request, string AudioExtension);

/// <summary>A song to analyse: timing the person set by hand, or null to detect it.</summary>
/// <param name="Bpm">The tempo, for the whole song.</param>
/// <param name="OffsetMs">Where the first beat is, in milliseconds from the start of the song.</param>
public sealed record AnalysisRequest(double? Bpm = null, double? OffsetMs = null);

/// <summary>
/// A song to analyse, handed to an agent: it downloads it from <see cref="Protocol.Routes.JobAudio"/>, uploads an
/// <see cref="AnalysisReport"/> (JSON) to <see cref="Protocol.Routes.JobUpload"/> and finishes the job.
/// </summary>
/// <param name="Maps">How many beatmaps (.osu) came with the song to compare the analysis with, each downloaded from
/// <see cref="Protocol.Routes.JobMap"/> (only sent to agents that can read them, <see cref="Protocol.Features.Maps"/>).</param>
public sealed record AnalysisAssignment(string JobId, AnalysisRequest Request, string AudioExtension, int Maps = 0);

/// <summary>What an agent tells the site about itself when it connects.</summary>
/// <param name="Name">The PC's name, shown on the page.</param>
/// <param name="Model">The model file it generates with.</param>
/// <param name="Authors">The mapper styles that model learned.</param>
/// <param name="Features">What it can do besides generating (<see cref="Protocol.Features"/>); null from older agents.</param>
public sealed record AgentInfo(
    int ProtocolVersion, string Name, string Version, string Model, IReadOnlyList<string> Authors, IReadOnlyList<string>? Features = null)
{
    public bool Can(string feature) => Features?.Contains(feature) == true;
}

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
/// <param name="Artist">The song's artist and <paramref name="Title"/>, once the agent has fetched a song from a link
/// (<see cref="JobRequest.SongUrl"/>): what the mapset is named, the person's own where they typed them.</param>
public sealed record JobProgress(
    string JobId,
    JobStage Stage,
    int DifficultyIndex = -1,
    int DifficultyCount = 0,
    string? DifficultyName = null,
    int Attempt = 0,
    double StarRating = 0,
    string? Artist = null,
    string? Title = null);

/// <summary>One finished difficulty.</summary>
/// <param name="Thinned">Notes were removed from the model's easiest output to reach an easy target.</param>
/// <param name="OverallDifficulty">The OD it is written with (older agents: null, osu!'s default 5).</param>
/// <param name="DrainRate">The HP drain it is written with (older agents: null, osu!'s default 5).</param>
public sealed record DifficultyResult(
    string Name,
    double TargetStars,
    double StarRating,
    int Notes,
    bool Thinned,
    double? OverallDifficulty = null,
    double? DrainRate = null);

/// <summary>A finished job: what each difficulty came out as (none for an analysis), and how long it took on the agent.</summary>
public sealed record JobResult(string JobId, IReadOnlyList<DifficultyResult> Difficulties, double Seconds);

/// <summary>
/// The model the site hands to agents, so friends' PCs need no model of their own and pick up retrained ones.
/// <see cref="Version"/> is the SHA-256 (hex) of the files' contents, in order.
/// </summary>
public sealed record ModelInfo(string Version, IReadOnlyList<string> Files, long Bytes);

/// <summary>What the site offers to download (null when it doesn't host it).</summary>
public sealed record Downloads(DownloadInfo? Agent);

public sealed record DownloadInfo(long Bytes, DateTimeOffset Updated);

/// <summary>
/// The agent the site hands out, for agents to update themselves: <see cref="Sha256"/> (hex) of the file, which an
/// agent compares with its own.
/// </summary>
public sealed record AgentRelease(string Sha256, long Bytes);

/// <summary>What the site accepts, checked on both ends.</summary>
public static class JobLimits
{
    public const int MaxDifficulties = 10;
    public const double MinStars = 0.5;
    public const double MaxStars = 15.0;
    public const int MaxTextLength = 200;
    public const long MaxAudioBytes = 64L * 1024 * 1024;
    public const long MaxResultBytes = 96L * 1024 * 1024;

    /// <summary>Songs fetched from a link (<see cref="JobRequest.SongUrl"/>): at most this long…</summary>
    public const int MaxLinkedSongMinutes = 120;

    /// <summary>…and kept as this format.</summary>
    public const string LinkedSongExtension = ".mp3";

    /// <summary>Links are at most this long.</summary>
    public const int MaxLinkLength = 300;

    private static readonly IReadOnlySet<string> LinkHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com", "youtu.be",
    };

    /// <summary>Beatmaps (.osu) sent with a song to analyse, to compare the analysis with: at most this many…</summary>
    public const int MaxMaps = 16;

    /// <summary>…each at most this big…</summary>
    public const long MaxMapBytes = 4L * 1024 * 1024;

    /// <summary>…and all of them together at most this big.</summary>
    public const long MaxMapsBytes = 16L * 1024 * 1024;

    public const string MapExtension = ".osu";

    /// <summary>Song formats the mapper decodes.</summary>
    public static readonly IReadOnlySet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".ogg", ".wav" };

    /// <summary>What is wrong with a request, or null when it is fine.</summary>
    public static string? Problem(JobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        // A song from a link can be named after its video.
        if (request.SongUrl is { } link && LinkProblem(link) is { } linkProblem)
            return linkProblem;
        if (request.SongUrl is null && string.IsNullOrWhiteSpace(request.Title))
            return "The song needs a title.";
        if (request.SongUrl is null && string.IsNullOrWhiteSpace(request.Artist))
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
        if (!double.IsFinite(request.Bursts) || request.Bursts is < -1.0 or > 1.0)
            return "Bursts must be between -1 and 1.";
        return TimingProblem(request.Bpm, request.OffsetMs);
    }

    /// <summary>What is wrong with a link to a song, or null when it is a YouTube one (the agent checks it's a video).</summary>
    public static string? LinkProblem(string link)
    {
        ArgumentNullException.ThrowIfNull(link);
        if (link.Length > MaxLinkLength)
            return $"Links are limited to {MaxLinkLength} characters.";
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || !LinkHosts.Contains(uri.Host))
            return "Only YouTube links can be used.";
        return null;
    }

    public const double MinBpm = 20.0;
    public const double MaxBpm = 1000.0;
    public const double MaxOffsetMs = 60 * 60 * 1000.0;

    /// <summary>What is wrong with an analysis request, or null when it is fine.</summary>
    public static string? Problem(AnalysisRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return TimingProblem(request.Bpm, request.OffsetMs);
    }

    private static string? TimingProblem(double? bpm, double? offsetMs)
    {
        if (bpm is { } tempo && (!double.IsFinite(tempo) || tempo < MinBpm || tempo > MaxBpm))
            return $"The BPM must be between {MinBpm} and {MaxBpm}.";
        if (offsetMs is { } offset && (!double.IsFinite(offset) || Math.Abs(offset) > MaxOffsetMs))
            return "The offset must be within an hour of the song's start.";
        return null;
    }
}
