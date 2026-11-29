using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using TaikoMapper.Remote;

namespace TaikoMapper.Web.Agents;

/// <summary>
/// Authenticates agents by the token they got when pairing: <c>Authorization: Bearer …</c>, or the
/// <c>access_token</c> query parameter on the hub path (where some SignalR transports can't send headers).
/// </summary>
public sealed class AgentToken(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, AgentRegistry agents)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "AgentToken";
    public const string Policy = "Agent";
    public const string WorkspaceClaim = "workspace";
    public const string AgentClaim = "agent";

    /// <summary>The workspace an authenticated agent belongs to.</summary>
    public static string WorkspaceOf(ClaimsPrincipal user) =>
        user.FindFirstValue(WorkspaceClaim) ?? throw new InvalidOperationException("Not an agent.");

    public static string AgentIdOf(ClaimsPrincipal user) =>
        user.FindFirstValue(AgentClaim) ?? throw new InvalidOperationException("Not an agent.");

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = TokenOf(Request);
        if (token is null)
            return Task.FromResult(AuthenticateResult.NoResult());

        var agent = agents.Authenticate(token);
        if (agent is null)
            return Task.FromResult(AuthenticateResult.Fail("Unknown agent token: pair this PC again."));

        var identity = new ClaimsIdentity([new Claim(WorkspaceClaim, agent.Workspace), new Claim(AgentClaim, agent.Id)], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    private static string? TokenOf(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.Ordinal))
            return header["Bearer ".Length..].Trim();
        if (request.Path.StartsWithSegments(Protocol.Routes.AgentHub) && request.Query["access_token"] is { Count: > 0 } query)
            return query.ToString();
        return null;
    }
}
