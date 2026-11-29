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

/// <summary>Starting a job (page), fetching its song and uploading its .osz (agent), downloading the .osz (page).</summary>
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
                jobs.Get(id) is { Stage: JobStage.Done } job && job.Workspace == Workspace.Of(http)
                    ? Results.File(job.ResultPath, "application/x-osu-beatmap-archive", FileNameOf(job.Request))
                    : Results.NotFound())
            .RequireAuthorization(BrowserAccess.Policy);

        app.MapGet("/api/agent/jobs/{id}/audio", (string id, ClaimsPrincipal user, JobStore jobs) =>
                jobs.Get(id) is { } job && job.Workspace == AgentToken.WorkspaceOf(user)
                    ? Results.File(job.AudioPath, "application/octet-stream")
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
        if (form.Files.GetFile("audio") is not { Length: > 0 } audio)
            return BadRequest("Choose a song.");
        var extension = Path.GetExtension(audio.FileName).ToLowerInvariant();
        if (!JobLimits.AudioExtensions.Contains(extension))
            return BadRequest("The song must be an .mp3, .ogg or .wav file.");
        if (audio.Length > JobLimits.MaxAudioBytes)
            return Results.Problem($"The song is larger than {JobLimits.MaxAudioBytes / 1024 / 1024} MB.", statusCode: StatusCodes.Status413PayloadTooLarge);

        JobRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<JobRequest>(form["request"].ToString(), Json);
        }
        catch (JsonException)
        {
            request = null;
        }
        if (request is null)
            return BadRequest("The request is malformed.");
        if (JobLimits.Problem(request) is { } problem)
            return BadRequest(problem);

        if (agents.OnlineFor(workspace) is not { Info: { } info } agent)
            return Conflict("Your PC isn't connected: start the agent on it first.");
        if (request.Author is { } author && !info.Authors.Contains(author))
            return BadRequest($"The model on your PC has no mapper named '{author}'.");
        // Reserved atomically (two tabs can't both start one); jobs that went silent are failed, and their pages told.
        var job = jobs.Reserve(workspace, request, extension, out var silent);
        foreach (var stale in silent)
            await browsers.Clients.Group(workspace).SendAsync(Protocol.ToBrowser.Failed, stale.Id, stale.Error, CancellationToken.None);
        if (job is null)
            return Conflict("A mapset is already being generated: wait for it to finish.");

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
        jobs.Assigned(job, agent.AgentId);

        // Not the request's token: once the song is saved, the job must reach the PC even if the page went away.
        await agentHub.Clients.Client(agent.ConnectionId)
            .SendAsync(Protocol.ToAgent.Assign, new JobAssignment(job.Id, request, job.AudioExtension), CancellationToken.None);
        return Results.Ok(new Started(job.Id));
    }

    private static IResult BadRequest(string message) => Results.Problem(message, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Conflict(string message) => Results.Problem(message, statusCode: StatusCodes.Status409Conflict);
}
