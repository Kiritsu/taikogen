using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using TaikoMapper.Remote;
using TaikoMapper.Web.Access;
using TaikoMapper.Web.Agents;
using TaikoMapper.Web.Browser;

namespace TaikoMapper.Web.Jobs;

/// <summary>
/// Starting a job or an analysis (page), fetching its song and uploading its .osz or report (agent), downloading the
/// .osz or report (page).
/// </summary>
public static class JobEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly char[] Forbidden = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public sealed record Started(string JobId);

    public static void MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Protocol.Routes.Jobs, (HttpContext http, JobStore jobs) => Results.Ok(jobs.ViewsFor(Workspace.Of(http))))
            .RequireAuthorization(BrowserAccess.Policy);

        app.MapPost(Protocol.Routes.Jobs, StartAsync)
            .RequireAuthorization(BrowserAccess.Policy)
            .RequireSameOrigin()
            .DisableAntiforgery() // SameSite cookies + the X-Taiko header already stop cross-site posts
            .WithMetadata(new RequestSizeLimitAttribute(JobLimits.MaxAudioBytes + 1_000_000));

        app.MapGet("/api/jobs/{id}/result", (string id, HttpContext http, JobStore jobs) =>
                jobs.Get(id) is { Stage: JobStage.Done, Request: { } request } job && job.Workspace == Workspace.Of(http)
                    ? Results.File(job.ResultPath, "application/x-osu-beatmap-archive", FileNameOf(request))
                    : Results.NotFound())
            .RequireAuthorization(BrowserAccess.Policy);

        app.MapPost(Protocol.Routes.Analyses, StartAnalysisAsync)
            .RequireAuthorization(BrowserAccess.Policy)
            .RequireSameOrigin()
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(JobLimits.MaxAudioBytes + JobLimits.MaxMapsBytes + 1_000_000));

        app.MapGet("/api/analyses/{id}", (string id, HttpContext http, JobStore jobs) =>
                jobs.Get(id) is { IsAnalysis: true } job && job.Workspace == Workspace.Of(http)
                    ? Results.Ok(jobs.AnalysisViewOf(job))
                    : Results.NotFound())
            .RequireAuthorization(BrowserAccess.Policy);

        app.MapGet("/api/analyses/{id}/result", (string id, HttpContext http, JobStore jobs) =>
                jobs.Get(id) is { Stage: JobStage.Done, IsAnalysis: true } job && job.Workspace == Workspace.Of(http)
                    ? Results.File(job.ResultPath, "application/json")
                    : Results.NotFound())
            .RequireAuthorization(BrowserAccess.Policy);

        // A job from a link has no song here: its PC fetches it.
        app.MapGet("/api/agent/jobs/{id}/audio", (string id, ClaimsPrincipal user, JobStore jobs) =>
                jobs.Get(id) is { } job && job.Workspace == AgentToken.WorkspaceOf(user) && File.Exists(job.AudioPath)
                    ? Results.File(job.AudioPath, "application/octet-stream")
                    : Results.NotFound())
            .RequireAuthorization(AgentToken.Policy);

        app.MapGet("/api/agent/jobs/{id}/maps/{index:int}", (string id, int index, ClaimsPrincipal user, JobStore jobs) =>
                jobs.Get(id) is { } job && job.Workspace == AgentToken.WorkspaceOf(user) && index >= 0 && index < job.MapCount
                    ? Results.File(job.MapPath(index), "application/octet-stream")
                    : Results.NotFound())
            .RequireAuthorization(AgentToken.Policy);

        app.MapPut("/api/agent/jobs/{id}/result", async (string id, HttpContext http, ClaimsPrincipal user, JobStore jobs, CancellationToken cancellationToken) =>
            {
                if (jobs.Get(id) is not { IsActive: true } job || job.Workspace != AgentToken.WorkspaceOf(user))
                    return Results.NotFound();
                try
                {
                    await jobs.SaveResultAsync(job, http.Request.Body, JobLimits.MaxResultBytes, cancellationToken);
                }
                catch (InvalidDataException ex)
                {
                    return Results.Problem(ex.Message, statusCode: StatusCodes.Status413PayloadTooLarge);
                }
                return Results.NoContent();
            })
            .RequireAuthorization(AgentToken.Policy)
            .WithMetadata(new RequestSizeLimitAttribute(JobLimits.MaxResultBytes + 1_000_000));
    }

    /// <summary>The .osz's download name: "Artist - Title.osz".</summary>
    public static string FileNameOf(JobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var name = $"{request.Artist} - {request.Title}.osz".ToCharArray();
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsControl(name[i]) || Array.IndexOf(Forbidden, name[i]) >= 0)
                name[i] = '_';
        }
        return new string(name);
    }

    private static async Task<IResult> StartAsync(
        HttpContext http, JobStore jobs, AgentRegistry agents, IHubContext<AgentHub> agentHub, IHubContext<BrowserHub> browsers, CancellationToken cancellationToken)
    {
        var workspace = Workspace.Of(http);
        if (!http.Request.HasFormContentType)
            return BadRequest("Send the song and the request as a form.");
        var form = await http.Request.ReadFormAsync(cancellationToken);
        if (Deserialize<JobRequest>(form) is not { } request)
            return BadRequest("The request is malformed.");

        // The song comes with the job, or the agent fetches it from a link (as an .mp3).
        IFormFile? audio = null;
        string extension;
        if (request.SongUrl is null)
        {
            (audio, extension, var invalid) = SongOf(form);
            if (invalid is not null)
                return invalid;
        }
        else
        {
            if (form.Files.GetFile("audio") is not null)
                return BadRequest("Send a song or a link to one, not both.");
            extension = JobLimits.LinkedSongExtension;
        }
        if (JobLimits.Problem(request) is { } problem)
            return BadRequest(problem);

        if (agents.OnlineFor(workspace) is not { Info: { } info } agent)
            return Conflict("Your PC isn't connected: start the agent on it first.");
        if (request.SongUrl is not null && !info.Can(Protocol.Features.Links))
            return Conflict("Your PC runs an older agent that can't fetch songs from links: download it again and restart it, or choose the song's file.");
        if (request.Author is { } author && !info.Authors.Contains(author))
            return BadRequest($"The model on your PC has no mapper named '{author}'.");
        if ((request.Bpm is not null || request.OffsetMs is not null) && !info.Can(Protocol.Features.Timing))
            return Conflict("Your PC runs an older agent that can't use timing set by hand: download it again and restart it, or leave the timing empty.");
        // Reserved atomically (two tabs can't both start one); jobs that went silent are failed, and their pages told.
        var job = jobs.Reserve(workspace, request, extension, out var silent);
        await TellSilentAsync(browsers, workspace, silent);
        if (job is null)
            return Conflict("Your PC is busy with another song: wait for it to finish.");

        if (audio is not null)
            await SaveSongAsync(jobs, job, audio, cancellationToken);
        jobs.Assigned(job, agent.AgentId);

        // Not the request's token: once the song is saved, the job must reach the PC even if the page went away.
        await agentHub.Clients.Client(agent.ConnectionId)
            .SendAsync(Protocol.ToAgent.Assign, new JobAssignment(job.Id, request, job.AudioExtension), CancellationToken.None);
        return Results.Ok(new Started(job.Id));
    }

    private static async Task<IResult> StartAnalysisAsync(
        HttpContext http, JobStore jobs, AgentRegistry agents, IHubContext<AgentHub> agentHub, IHubContext<BrowserHub> browsers, CancellationToken cancellationToken)
    {
        var workspace = Workspace.Of(http);
        var (form, audio, extension, invalid) = await ReadSongAsync(http, cancellationToken);
        if (invalid is not null)
            return invalid;
        var request = form!.ContainsKey("request") ? Deserialize<AnalysisRequest>(form) : new AnalysisRequest();
        if (request is null)
            return BadRequest("The request is malformed.");
        if (JobLimits.Problem(request) is { } problem)
            return BadRequest(problem);
        var maps = form.Files.GetFiles("map");
        if (MapsProblem(maps) is { } mapsProblem)
            return mapsProblem;

        if (agents.OnlineFor(workspace) is not { Info: { } info } agent)
            return Conflict("Your PC isn't connected: start the agent on it first.");
        if (!info.Can(Protocol.Features.Analysis))
            return Conflict("The agent on your PC is too old to analyse songs: download it again from the main page and restart it.");
        if (maps.Count > 0 && !info.Can(Protocol.Features.Maps))
            return Conflict("The agent on your PC is too old to read beatmaps: download it again from the main page and restart it, or analyse the song alone.");
        var job = jobs.ReserveAnalysis(workspace, request, extension!, out var silent, maps.Count);
        await TellSilentAsync(browsers, workspace, silent);
        if (job is null)
            return Conflict("Your PC is busy with another song: wait for it to finish.");

        await SaveSongAsync(jobs, job, audio!, cancellationToken);
        await SaveMapsAsync(jobs, job, maps, cancellationToken);
        jobs.Assigned(job, agent.AgentId);
        await agentHub.Clients.Client(agent.ConnectionId)
            .SendAsync(Protocol.ToAgent.Analyze, new AnalysisAssignment(job.Id, request, job.AudioExtension, job.MapCount), CancellationToken.None);
        return Results.Ok(new Started(job.Id));
    }

    /// <summary>The form's song ("audio"), checked: an .mp3, .ogg or .wav within the size limit. Else the problem.</summary>
    private static async Task<(IFormCollection? Form, IFormFile? Audio, string? Extension, IResult? Problem)> ReadSongAsync(
        HttpContext http, CancellationToken cancellationToken)
    {
        if (!http.Request.HasFormContentType)
            return (null, null, null, BadRequest("Send the song and the request as a form."));

        var form = await http.Request.ReadFormAsync(cancellationToken);
        var (audio, extension, problem) = SongOf(form);
        return (form, audio, extension, problem);
    }

    private static (IFormFile? Audio, string Extension, IResult? Problem) SongOf(IFormCollection form)
    {
        if (form.Files.GetFile("audio") is not { Length: > 0 } audio)
            return (null, "", BadRequest("Choose a song."));
        var extension = Path.GetExtension(audio.FileName).ToLowerInvariant();
        if (!JobLimits.AudioExtensions.Contains(extension))
            return (null, "", BadRequest("The song must be an .mp3, .ogg or .wav file."));
        if (audio.Length > JobLimits.MaxAudioBytes)
            return (null, "", Results.Problem($"The song is larger than {JobLimits.MaxAudioBytes / 1024 / 1024} MB.", statusCode: StatusCodes.Status413PayloadTooLarge));
        return (audio, extension, null);
    }

    /// <summary>What is wrong with the beatmaps sent to compare with (the form's "map" files), or null.</summary>
    private static IResult? MapsProblem(IReadOnlyList<IFormFile> maps)
    {
        if (maps.Count > JobLimits.MaxMaps)
            return BadRequest($"Send at most {JobLimits.MaxMaps} beatmaps to compare with.");
        foreach (var map in maps)
        {
            if (!string.Equals(Path.GetExtension(map.FileName), JobLimits.MapExtension, StringComparison.OrdinalIgnoreCase))
                return BadRequest("Beatmaps to compare with must be .osu files.");
            if (map.Length is 0 or > JobLimits.MaxMapBytes)
                return BadRequest($"A beatmap to compare with must be under {JobLimits.MaxMapBytes / 1024 / 1024} MB.");
        }
        if (maps.Sum(m => m.Length) > JobLimits.MaxMapsBytes)
            return BadRequest($"The beatmaps to compare with must be under {JobLimits.MaxMapsBytes / 1024 / 1024} MB together.");
        return null;
    }

    private static async Task SaveMapsAsync(JobStore jobs, Job job, IReadOnlyList<IFormFile> maps, CancellationToken cancellationToken)
    {
        try
        {
            for (var i = 0; i < maps.Count; i++)
            {
                await using var stream = maps[i].OpenReadStream();
                await jobs.SaveMapAsync(job, i, stream, cancellationToken);
            }
        }
        catch (Exception)
        {
            jobs.Fail(job, "The beatmaps' upload didn't finish.");
            throw;
        }
    }

    /// <summary>The form's "request" field, or null when it isn't valid JSON of that shape.</summary>
    private static T? Deserialize<T>(IFormCollection form) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(form["request"].ToString(), Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task SaveSongAsync(JobStore jobs, Job job, IFormFile audio, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = audio.OpenReadStream();
            await jobs.SaveAudioAsync(job, stream, cancellationToken);
        }
        catch (Exception)
        {
            jobs.Fail(job, "The song's upload didn't finish.");
            throw;
        }
    }

    private static async Task TellSilentAsync(IHubContext<BrowserHub> browsers, string workspace, IReadOnlyList<Job> silent)
    {
        foreach (var stale in silent)
            await browsers.Clients.Group(workspace).SendAsync(Protocol.ToBrowser.Failed, stale.Id, stale.Error, CancellationToken.None);
    }

    private static IResult BadRequest(string message) => Results.Problem(message, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Conflict(string message) => Results.Problem(message, statusCode: StatusCodes.Status409Conflict);
}
