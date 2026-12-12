using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using TaikoMapper.Remote;

namespace TaikoMapper.Web.Jobs;

/// <summary>A job as the page sees it (e.g. to pick up again after a reload).</summary>
public sealed record JobView(
    string Id,
    JobStage Stage,
    DateTimeOffset Created,
    JobRequest Request,
    IReadOnlyList<JobProgress> Difficulties,
    JobProgress? Latest,
    JobResult? Result,
    string? Error);

/// <summary>An analysis as the page sees it.</summary>
public sealed record AnalysisView(string Id, JobStage Stage, AnalysisRequest Request, string? Error);

/// <summary>
/// One mapset being made — or one song being analysed (<see cref="Analysis"/> is set, <see cref="Request"/> isn't): who
/// asked, what for, where its song and result are, and how far it got.
/// </summary>
public sealed class Job(
    string id, string workspace, JobRequest? request, AnalysisRequest? analysis, string folder, string audioExtension, DateTimeOffset created, int maps = 0)
{
    public string Id { get; } = id;
    public string Workspace { get; } = workspace;

    /// <summary>The mapset asked for, named as the agent named a song from a link; null for an analysis.</summary>
    public JobRequest? Request { get; internal set; } = request;

    /// <summary>The analysis asked for; null for a mapset.</summary>
    public AnalysisRequest? Analysis { get; } = analysis;

    public bool IsAnalysis => Analysis is not null;
    public string AudioExtension { get; } = audioExtension;
    public string Folder { get; } = folder;
    public string AudioPath => Path.Combine(Folder, "audio" + AudioExtension);

    /// <summary>How many beatmaps came with an analysis's song, to compare with (<see cref="MapPath"/>).</summary>
    public int MapCount { get; } = maps;

    public string MapPath(int index) => Path.Combine(Folder, $"map{index}{JobLimits.MapExtension}");

    /// <summary>The .osz, or for an analysis its report (JSON).</summary>
    public string ResultPath => Path.Combine(Folder, IsAnalysis ? "analysis.json" : "result.osz");
    public DateTimeOffset Created { get; } = created;

    public JobStage Stage { get; internal set; } = JobStage.Queued;
    public string? AgentId { get; internal set; }
    public DateTimeOffset Updated { get; internal set; } = created;
    public JobProgress? Latest { get; internal set; }
    public JobResult? Result { get; internal set; }
    public string? Error { get; internal set; }
    public bool HasResultFile { get; internal set; }

    /// <summary>The latest progress of each difficulty, by index.</summary>
    internal SortedDictionary<int, JobProgress> Difficulties { get; } = [];

    public bool IsActive => Stage is not (JobStage.Done or JobStage.Failed);
}

/// <summary>
/// The jobs of every workspace, in memory, with each job's song and .osz in its own folder under the data path.
/// Jobs are deleted <see cref="StorageOptions.KeepJobsMinutes"/> after their last activity (and on restart). A
/// workspace runs one job at a time, mapset or analysis: its PC works through them one by one.
/// </summary>
public sealed class JobStore
{
    /// <summary>A job that reported nothing for this long is taken as lost (e.g. its PC restarted).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    private readonly string _root;
    private readonly TimeSpan _keep;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Job> _jobs = [];

    public JobStore(IOptions<StorageOptions> storage, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(storage);
        _root = Path.Combine(storage.Value.DataPath, "jobs");
        _keep = TimeSpan.FromMinutes(Math.Max(1, storage.Value.KeepJobsMinutes));
        _time = time;

        // Jobs live in memory: whatever a previous run left on disk can't be reached any more.
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
        Directory.CreateDirectory(_root);
    }

    /// <summary>
    /// Registers a new job for <paramref name="workspace"/> unless one is still running (then null) — atomically, so
    /// two simultaneous starts can't both pass. Jobs that went silent are failed first and returned in
    /// <paramref name="silent"/>, for their pages to be told. The song is saved afterwards (<see cref="SaveAudioAsync"/>).
    /// </summary>
    public Job? Reserve(string workspace, JobRequest request, string audioExtension, out IReadOnlyList<Job> silent) =>
        Reserve(workspace, request, null, audioExtension, out silent);

    /// <summary><see cref="Reserve(string, JobRequest, string, out IReadOnlyList{Job})"/>, for an analysis.</summary>
    /// <param name="maps">How many beatmaps come with the song (saved by <see cref="SaveMapAsync"/>).</param>
    public Job? ReserveAnalysis(string workspace, AnalysisRequest request, string audioExtension, out IReadOnlyList<Job> silent, int maps = 0) =>
        Reserve(workspace, null, request, audioExtension, out silent, maps);

    private Job? Reserve(string workspace, JobRequest? request, AnalysisRequest? analysis, string audioExtension, out IReadOnlyList<Job> silent, int maps = 0)
    {
        lock (_gate)
        {
            silent = FailSilentLocked(workspace);
            if (_jobs.Values.Any(j => j.Workspace == workspace && j.IsActive))
                return null;

            var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var job = new Job(id, workspace, request, analysis, Path.Combine(_root, id), audioExtension.ToLowerInvariant(), _time.GetUtcNow(), maps);
            _jobs[id] = job;
            return job;
        }
    }

    public async Task SaveAudioAsync(Job job, Stream audio, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(job.Folder);
        await using var file = File.Create(job.AudioPath);
        await audio.CopyToAsync(file, cancellationToken);
    }

    public async Task SaveMapAsync(Job job, int index, Stream map, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, job.MapCount);
        Directory.CreateDirectory(job.Folder);
        await using var file = File.Create(job.MapPath(index));
        await map.CopyToAsync(file, cancellationToken);
    }

    /// <summary><see cref="Reserve"/> then <see cref="SaveAudioAsync"/>; throws when the workspace already has a running job.</summary>
    public async Task<Job> CreateAsync(string workspace, JobRequest request, Stream audio, string audioExtension, CancellationToken cancellationToken)
    {
        var job = Reserve(workspace, request, audioExtension, out _) ?? throw new InvalidOperationException("A job is already running.");
        await SaveAudioAsync(job, audio, cancellationToken);
        return job;
    }

    public Job? Get(string id)
    {
        lock (_gate)
            return _jobs.GetValueOrDefault(id);
    }

    /// <summary>The workspace's job that is still running, if any. One that went silent is failed first.</summary>
    public Job? ActiveFor(string workspace) => ActiveFor(workspace, out _);

    /// <inheritdoc cref="ActiveFor(string)"/>
    /// <param name="silent">The jobs that were failed for going silent, for their pages to be told.</param>
    public Job? ActiveFor(string workspace, out IReadOnlyList<Job> silent)
    {
        lock (_gate)
        {
            silent = FailSilentLocked(workspace);
            return _jobs.Values.FirstOrDefault(j => j.Workspace == workspace && j.IsActive);
        }
    }

    private List<Job> FailSilentLocked(string workspace)
    {
        var now = _time.GetUtcNow();
        var silent = _jobs.Values.Where(j => j.Workspace == workspace && j.IsActive && now - j.Updated > StaleAfter).ToList();
        foreach (var job in silent)
            FailLocked(job, "Your PC stopped answering during this job.");
        return silent;
    }

    /// <summary>The workspace's mapsets, newest first.</summary>
    public IReadOnlyList<JobView> ViewsFor(string workspace)
    {
        lock (_gate)
            return [.. _jobs.Values.Where(j => j.Workspace == workspace && !j.IsAnalysis).OrderByDescending(j => j.Created).Select(ViewLocked)];
    }

    /// <summary>An analysis as its page sees it.</summary>
    public AnalysisView AnalysisViewOf(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.Analysis is not { } request)
            throw new ArgumentException("Not an analysis.", nameof(job));
        lock (_gate)
            return new AnalysisView(job.Id, job.Stage, request, job.Error);
    }

    public void Assigned(Job job, string agentId)
    {
        lock (_gate)
        {
            job.AgentId = agentId;
            job.Updated = _time.GetUtcNow();
        }
    }

    public void Progress(Job job, JobProgress progress)
    {
        lock (_gate)
        {
            if (!job.IsActive)
                return;
            job.Stage = progress.Stage;
            job.Latest = progress;
            job.Updated = _time.GetUtcNow();
            // A song fetched from a link: the mapset (and its download) takes the names the agent found.
            if (job.Request is { SongUrl: not null } request && progress.Artist is { Length: > 0 } artist && progress.Title is { Length: > 0 } title)
            {
                job.Request = request with
                {
                    Artist = artist[..Math.Min(artist.Length, JobLimits.MaxTextLength)],
                    Title = title[..Math.Min(title.Length, JobLimits.MaxTextLength)],
                };
            }
            if (progress.DifficultyIndex >= 0)
                job.Difficulties[progress.DifficultyIndex] = progress;
        }
    }

    public async Task SaveResultAsync(Job job, Stream osz, long maxBytes, CancellationToken cancellationToken)
    {
        // A job from a link sent no song: its folder starts with the result.
        Directory.CreateDirectory(job.Folder);
        var temp = job.ResultPath + ".part";
        await using (var file = File.Create(temp))
        {
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await osz.ReadAsync(buffer, cancellationToken)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException("The .osz is larger than the site accepts.");
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        File.Move(temp, job.ResultPath, overwrite: true);

        lock (_gate)
        {
            job.HasResultFile = true;
            job.Updated = _time.GetUtcNow();
        }
    }

    public void Complete(Job job, JobResult result)
    {
        lock (_gate)
        {
            job.Result = result;
            job.Stage = JobStage.Done;
            job.Updated = _time.GetUtcNow();
        }
    }

    public void Fail(Job job, string message)
    {
        lock (_gate)
            FailLocked(job, message);
    }

    /// <summary>A mapset as its page sees it; null for an analysis (<see cref="AnalysisViewOf"/>).</summary>
    public JobView? ViewOf(Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (job.IsAnalysis)
            return null;
        lock (_gate)
            return ViewLocked(job);
    }

    /// <summary>
    /// Deletes jobs whose last activity is older than the keep time (a running job keeps reporting, so it is never
    /// deleted under its PC); returns how many.
    /// </summary>
    public int Expire()
    {
        List<Job> expired;
        lock (_gate)
        {
            var cutoff = _time.GetUtcNow() - _keep;
            expired = [.. _jobs.Values.Where(j => j.Updated < cutoff)];
            foreach (var job in expired)
                _jobs.Remove(job.Id);
        }

        foreach (var job in expired)
        {
            try
            {
                Directory.Delete(job.Folder, recursive: true);
            }
            catch (IOException)
            {
                // A download still reading it; the next pass (or a restart) removes it.
            }
        }
        return expired.Count;
    }

    private void FailLocked(Job job, string message)
    {
        if (!job.IsActive)
            return;
        job.Stage = JobStage.Failed;
        job.Error = message;
        job.Updated = _time.GetUtcNow();
    }

    private static JobView ViewLocked(Job job) =>
        new(job.Id, job.Stage, job.Created, job.Request!, [.. job.Difficulties.Values], job.Latest, job.Result, job.Error);
}

/// <summary>Deletes expired jobs every minute.</summary>
public sealed class JobCleanup(JobStore jobs, TimeProvider time, ILogger<JobCleanup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var removed = jobs.Expire();
            if (removed > 0)
                logger.LogInformation("Deleted {Count} expired job(s).", removed);
        }
    }
}
