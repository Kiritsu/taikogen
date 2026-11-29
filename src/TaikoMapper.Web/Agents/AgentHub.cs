using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using TaikoMapper.Remote;
using TaikoMapper.Web.Browser;
using TaikoMapper.Web.Jobs;

namespace TaikoMapper.Web.Agents;

/// <summary>
/// Where agents connect (with their pairing token). Their job reports are checked against their workspace and
/// passed on to that workspace's pages. Method names are <see cref="Protocol.FromAgent"/>'s.
/// </summary>
[Authorize(Policy = AgentToken.Policy)]
public sealed class AgentHub(AgentRegistry agents, JobStore jobs, IHubContext<BrowserHub> browsers, ILogger<AgentHub> logger) : Hub
{
    private const int MaxMessageLength = 500;

    private string WorkspaceId => AgentToken.WorkspaceOf(Context.User!);
    private string AgentId => AgentToken.AgentIdOf(Context.User!);

    public override async Task OnConnectedAsync()
    {
        agents.Connected(Context.ConnectionId, WorkspaceId, AgentId, Context.Abort);
        await base.OnConnectedAsync();
    }

    /// <param name="runningJobId">The job the agent is still working on, if any (after a reconnection).</param>
    public async Task Hello(AgentInfo info, string? runningJobId)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.ProtocolVersion != Protocol.Version)
            throw new HubException($"This site speaks protocol {Protocol.Version} but the agent speaks {info.ProtocolVersion}: update the agent.");

        agents.Hello(Context.ConnectionId, info);
        logger.LogInformation("Agent {Agent} ({Name}, {Version}) connected.", AgentId, info.Name, info.Version);

        // A job this PC had but isn't running any more (it restarted) will never finish; nor will one that went silent
        // (failed by the sweep). The pages hear about both.
        var active = jobs.ActiveFor(WorkspaceId, out var silent);
        foreach (var stale in silent)
            await browsers.Clients.Group(WorkspaceId).SendAsync(Protocol.ToBrowser.Failed, stale.Id, stale.Error);
        if (active is { } job && job.AgentId == AgentId && job.Id != runningJobId)
            await FailAsync(job, "Your PC restarted during this job.");

        await SendStatusAsync();
    }

    public async Task Progress(JobProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var job = OwnJob(progress.JobId);
        jobs.Progress(job, progress);
        await browsers.Clients.Group(WorkspaceId).SendAsync(Protocol.ToBrowser.Progress, progress);
    }

    public async Task Finish(JobResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var job = OwnJob(result.JobId);
        if (!job.HasResultFile)
            throw new HubException("Upload the .osz before finishing the job.");

        jobs.Complete(job, result);
        await browsers.Clients.Group(WorkspaceId).SendAsync(Protocol.ToBrowser.Finished, result);
    }

    public Task Fail(string jobId, string message) =>
        FailAsync(OwnJob(jobId), string.IsNullOrWhiteSpace(message) ? "The job failed." : message[..Math.Min(message.Length, MaxMessageLength)]);

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        agents.Disconnected(Context.ConnectionId);
        await SendStatusAsync();
        await base.OnDisconnectedAsync(exception);
    }

    private Job OwnJob(string jobId) =>
        jobs.Get(jobId) is { } job && job.Workspace == WorkspaceId ? job : throw new HubException("Unknown job.");

    private async Task FailAsync(Job job, string message)
    {
        jobs.Fail(job, message);
        await browsers.Clients.Group(WorkspaceId).SendAsync(Protocol.ToBrowser.Failed, job.Id, message);
    }

    private Task SendStatusAsync() =>
        browsers.Clients.Group(WorkspaceId).SendAsync(Protocol.ToBrowser.Agent, agents.StatusOf(WorkspaceId));
}
