using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using TaikoMapper.Beatmap.Conversion;
using TaikoMapper.Beatmap.IO;
using TaikoMapper.Ml.Inference;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent;

/// <summary>A model ready to generate with: where it came from, how to show it, its config and its runtime.</summary>
public sealed record LoadedModel(string Path, string Label, ModelConfig Config, StyleModelRuntime Runtime);

/// <summary>A finished job: what goes back to the site, and where a copy of the .osz was kept on this PC (if asked).</summary>
public sealed record JobOutcome(JobResult Result, string? KeptOsz);

/// <summary>A finished analysis: what goes back to the site, and the report it uploaded.</summary>
public sealed record AnalysisOutcome(JobResult Result, AnalysisReport Report);

/// <summary>
/// Runs one job: downloads the song, generates every difficulty (reporting each step), packages the .osz, uploads it
/// and optionally keeps a copy — or, for an analysis, analyses the song and uploads the report. Its temporary files
/// are deleted whatever happens.
/// </summary>
public sealed class JobRunner(HttpClient http, Action<string> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="report">Sends a step to the site (in order).</param>
    /// <param name="model">The PC's model, to say what it thinks of the maps sent with the song; null says nothing.</param>
    public async Task<AnalysisOutcome> AnalyzeAsync(
        AnalysisAssignment assignment, Action<JobProgress> report, CancellationToken cancellationToken, LoadedModel? model = null)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        if (JobLimits.Problem(assignment.Request) is { } problem)
            throw new InvalidOperationException(problem);
        var folder = JobFolder(assignment.JobId, assignment.AudioExtension);
        var clock = Stopwatch.StartNew();
        try
        {
            report(new JobProgress(assignment.JobId, JobStage.Downloading));
            var audioPath = Path.Combine(folder, "audio" + assignment.AudioExtension);
            await DownloadAsync(Protocol.Routes.JobAudio(assignment.JobId), audioPath, cancellationToken);
            if (assignment.Maps is < 0 or > JobLimits.MaxMaps)
                throw new InvalidOperationException("The website sent too many maps.");
            var maps = new List<string>();
            for (var i = 0; i < assignment.Maps; i++)
            {
                var mapPath = Path.Combine(folder, $"map{i}{JobLimits.MapExtension}");
                await DownloadAsync(Protocol.Routes.JobMap(assignment.JobId, i), mapPath, cancellationToken);
                maps.Add(mapPath);
            }

            report(new JobProgress(assignment.JobId, JobStage.Analyzing));
            var analysis = await Task.Run(() => SongAnalyzer.Analyze(audioPath, assignment.Request, maps, model), cancellationToken);

            report(new JobProgress(assignment.JobId, JobStage.Uploading));
            var reportPath = Path.Combine(folder, "analysis.json");
            await using (var file = File.Create(reportPath))
                await JsonSerializer.SerializeAsync(file, analysis, Json, cancellationToken);
            await UploadAsync(Protocol.Routes.JobUpload(assignment.JobId), reportPath, "application/json", cancellationToken);

            return new AnalysisOutcome(new JobResult(assignment.JobId, [], clock.Elapsed.TotalSeconds), analysis);
        }
        finally
        {
            DeleteFolder(folder);
        }
    }

    /// <param name="report">Sends a step to the site (in order).</param>
    /// <param name="keepIn">A folder to keep a copy of the .osz in, or null.</param>
    public async Task<JobOutcome> RunAsync(
        JobAssignment assignment, LoadedModel model, Action<JobProgress> report, string? keepIn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(model);
        var jobId = assignment.JobId;
        var request = assignment.Request;
        if (JobLimits.Problem(request) is { } problem)
            throw new InvalidOperationException(problem);

        var authorId = -1;
        if (request.Author is { } author && !model.Config.Authors.TryGetValue(author, out authorId))
            throw new InvalidOperationException($"This PC's model has no mapper named '{author}'.");

        var folder = JobFolder(jobId, assignment.AudioExtension);
        var clock = Stopwatch.StartNew();
        try
        {
            report(new JobProgress(assignment.JobId, JobStage.Downloading));
            var audioPath = Path.Combine(folder, "audio" + assignment.AudioExtension);
            if (request.SongUrl is { } link)
            {
                // From a link: what the person left empty is named after the video, and the site told so.
                var song = await LinkedSongs.FetchAsync(link, audioPath, cancellationToken);
                request = request with
                {
                    Artist = string.IsNullOrWhiteSpace(request.Artist) ? song.Artist : request.Artist,
                    Title = string.IsNullOrWhiteSpace(request.Title) ? song.Title : request.Title,
                };
                log($"{request.Artist} - {request.Title}");
                report(new JobProgress(assignment.JobId, JobStage.Downloading, Artist: request.Artist, Title: request.Title));
            }
            else
            {
                await DownloadAsync(Protocol.Routes.JobAudio(assignment.JobId), audioPath, cancellationToken);
            }

            var difficulties = request.Difficulties.Select(d => new DifficultyRequest(d.Stars, d.Name)).ToList();
            var options = new GenerationOptions(Bpm: request.Bpm, Offset: request.OffsetMs, Temperature: request.Temperature, Seed: request.Seed, Bursts: request.Bursts);
            var results = await Task.Run(
                () => new StyleGenerator().GenerateMapset(
                    audioPath, model.Runtime, model.Config, authorId, difficulties, options, p => report(ToProgress(assignment.JobId, p)), cancellationToken),
                cancellationToken);

            report(new JobProgress(assignment.JobId, JobStage.Packaging));
            var oszPath = Path.Combine(folder, "mapset.osz");
            var metadata = new MapsetMetadata(request.Title, request.Artist, request.Creator, request.Source, request.Tags);
            MapsetPackager.Write(oszPath, audioPath, metadata, [.. results.Select(r => new MapsetDifficulty(r.Name, r.Chart, r.Settings))]);

            report(new JobProgress(assignment.JobId, JobStage.Uploading));
            await UploadAsync(Protocol.Routes.JobUpload(assignment.JobId), oszPath, "application/x-osu-beatmap-archive", cancellationToken);

            foreach (var r in results)
                log($"  {r.Name,-14} {r.TargetStars,5:F2}★ → {r.StarRating,5:F2}★  {r.Chart.NoteCount,5} notes{Settings(r)}{(r.IsThinned ? "  (thinned)" : "")}");

            var kept = keepIn is null ? null : KeepCopy(oszPath, keepIn, request);
            var result = new JobResult(
                assignment.JobId,
                [.. results.Select(r => new DifficultyResult(
                    r.Name, r.TargetStars, r.StarRating, r.Chart.NoteCount, r.IsThinned, r.Settings?.OverallDifficulty, r.Settings?.DrainRate))],
                clock.Elapsed.TotalSeconds);
            return new JobOutcome(result, kept);
        }
        finally
        {
            DeleteFolder(folder);
        }
    }

    /// <summary>Checks the job's id and song format, and makes the job's temporary folder.</summary>
    private static string Settings(GeneratedDifficulty difficulty) =>
        difficulty.Settings is { } s ? FormattableString.Invariant($"  OD {s.OverallDifficulty:0.#} HP {s.DrainRate:0.#}") : string.Empty;

    private static string JobFolder(string jobId, string audioExtension)
    {
        // The id names a folder that is deleted afterwards: only the site's own format (32 hex digits) is accepted.
        if (jobId is not { Length: 32 } || !jobId.All(char.IsAsciiHexDigitLower))
            throw new InvalidOperationException("The website sent a job with an invalid id.");
        if (!JobLimits.AudioExtensions.Contains(audioExtension))
            throw new InvalidOperationException($"Can't decode {audioExtension} songs.");

        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "taikomapper-agent"));
        var folder = Path.GetFullPath(Path.Combine(root, jobId));
        if (!folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The website sent a job with an invalid id.");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: the OS cleans the temp folder eventually.
        }
    }

    /// <summary>
    /// Keeps a copy of the uploaded .osz as "Artist - Title.osz" (the name capped well under the 255-character limit).
    /// Best effort: the mapset is already on the site, so a failure here is logged, not a failed job.
    /// </summary>
    private string? KeepCopy(string oszPath, string folder, JobRequest request)
    {
        const int maxNameLength = 120;
        var name = MapsetPackager.Sanitize($"{request.Artist} - {request.Title}");
        if (name.Length > maxNameLength)
            name = name[..maxNameLength].TrimEnd();
        try
        {
            return OsuImport.Keep(oszPath, folder, name + ".osz");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"Couldn't keep a copy in {folder}: {ex.Message}");
            return null;
        }
    }

    private static JobProgress ToProgress(string jobId, GenerationProgress progress) => new(
        jobId,
        progress.Stage switch
        {
            GenerationStage.Analyzing => JobStage.Analyzing,
            GenerationStage.Attempt => JobStage.Attempt,
            _ => JobStage.DifficultyDone,
        },
        progress.DifficultyIndex,
        progress.DifficultyCount,
        progress.DifficultyName,
        progress.Attempt,
        progress.StarRating);

    private async Task DownloadAsync(string path, string destination, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var file = File.Create(destination);
        await response.Content.CopyToAsync(file, cancellationToken);
    }

    private async Task UploadAsync(string path, string filePath, string contentType, CancellationToken cancellationToken)
    {
        await using var file = File.OpenRead(filePath);
        using var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await http.PutAsync(path, content, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
