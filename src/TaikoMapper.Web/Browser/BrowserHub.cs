using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using TaikoMapper.Remote;
using TaikoMapper.Web.Access;
using TaikoMapper.Web.Agents;

namespace TaikoMapper.Web.Browser;

/// <summary>
/// Where pages connect, one group per workspace: they receive their PC's status and their jobs' progress
/// (<see cref="Protocol.ToBrowser"/>). Pages only listen; everything they do goes through the HTTP API.
/// </summary>
[Authorize(Policy = BrowserAccess.Policy)]
public sealed class BrowserHub(AgentRegistry agents) : Hub
{
    public override async Task OnConnectedAsync()
    {
        if (Workspace.Existing(Context.GetHttpContext()) is not { } workspace)
        {
            Context.Abort(); // the page sets the cookie; a hub connection without it isn't from the page
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, workspace);
        await Clients.Caller.SendAsync(Protocol.ToBrowser.Agent, agents.StatusOf(workspace));
        await base.OnConnectedAsync();
    }
}
