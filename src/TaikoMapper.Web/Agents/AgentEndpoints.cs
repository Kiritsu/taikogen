using Microsoft.AspNetCore.SignalR;
using TaikoMapper.Remote;
using TaikoMapper.Web.Access;
using TaikoMapper.Web.Browser;

namespace TaikoMapper.Web.Agents;

/// <summary>Pairing a PC with a workspace, listing and forgetting paired PCs.</summary>
public static class AgentEndpoints
{
    private const int MaxNameLength = 64;

    /// <summary>What the agent sends to pair: the code the page showed and the PC's name.</summary>
    public sealed record PairRequest(string Code, string? Name);

    /// <summary>The agent's token (keep it secret) and its id.</summary>
    public sealed record PairResponse(string Token, string AgentId);

    /// <summary>A code to show on the page, and the address the agent should use.</summary>
    public sealed record PairingCode(string Code, DateTimeOffset Expires, string Server);

    public sealed record PairedPc(string Id, string Name, DateTimeOffset PairedAt, bool Online);

    public sealed record AgentsView(AgentStatus Status, IReadOnlyList<PairedPc> Paired);

    public static void MapAgentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/pairing", (HttpContext http, PairingCodes codes) =>
            {
                var (code, expires) = codes.Create(Workspace.Of(http));
                var server = $"{http.Request.Scheme}://{http.Request.Host}{http.Request.PathBase}";
                return Results.Ok(new PairingCode(code, expires, server));
            })
            .RequireAuthorization(BrowserAccess.Policy)
            .RequireSameOrigin();

        app.MapGet("/api/agents", (HttpContext http, AgentRegistry agents) =>
            {
                var workspace = Workspace.Of(http);
                var online = agents.OnlineFor(workspace);
                var paired = agents.PairedWith(workspace)
                    .Select(a => new PairedPc(a.Id, a.Name, a.PairedAt, online?.AgentId == a.Id))
                    .ToList();
                return Results.Ok(new AgentsView(agents.StatusOf(workspace), paired));
            })
            .RequireAuthorization(BrowserAccess.Policy);

        app.MapDelete("/api/agents/{id}", async (string id, HttpContext http, AgentRegistry agents, IHubContext<BrowserHub> browsers) =>
            {
                var workspace = Workspace.Of(http);
                if (!agents.Unpair(workspace, id))
                    return Results.NotFound();
                await browsers.Clients.Group(workspace).SendAsync(Protocol.ToBrowser.Agent, agents.StatusOf(workspace));
                return Results.NoContent();
            })
            .RequireAuthorization(BrowserAccess.Policy)
            .RequireSameOrigin();

        // The agent has no cookie: the code it got from the page is its proof, once.
        app.MapPost(Protocol.Routes.Pair, (PairRequest request, HttpContext http, PairingCodes codes, AgentRegistry agents, PairingThrottle throttle) =>
            {
                if (throttle.Blocked(http) is { } wait)
                    return Results.Problem($"Too many wrong codes: try again in {Math.Ceiling(wait.TotalMinutes)} min.", statusCode: StatusCodes.Status429TooManyRequests);

                if (codes.Redeem(request.Code) is not { } workspace)
                {
                    throttle.Failed(http);
                    return Results.Problem("Unknown or expired code: get a new one on the site.", statusCode: StatusCodes.Status400BadRequest);
                }

                throttle.Succeeded(http);
                var name = string.IsNullOrWhiteSpace(request.Name) ? "PC" : request.Name.Trim();
                var (agent, token) = agents.Pair(workspace, name[..Math.Min(name.Length, MaxNameLength)]);
                return Results.Ok(new PairResponse(token, agent.Id));
            })
            .AllowAnonymous();
    }
}
