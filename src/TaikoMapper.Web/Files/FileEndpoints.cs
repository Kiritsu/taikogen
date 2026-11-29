using TaikoMapper.Remote;
using TaikoMapper.Web.Access;
using TaikoMapper.Web.Agents;

namespace TaikoMapper.Web.Files;

/// <summary>The model for agents, and the agent for pages.</summary>
public static class FileEndpoints
{
    public static void MapFileEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Protocol.Routes.Model, (ModelStore model) =>
                model.Current() is { } info ? Results.Ok(info) : Results.Problem("The site has no model yet.", statusCode: StatusCodes.Status404NotFound))
            .RequireAuthorization(AgentToken.Policy);

        app.MapGet("/api/agent/model/{file}", (string file, ModelStore model) =>
                model.PathOf(file) is { } path ? Results.File(path, "application/octet-stream", file) : Results.NotFound())
            .RequireAuthorization(AgentToken.Policy);

        app.MapGet("/api/downloads", (DownloadStore downloads) => Results.Ok(downloads.Current()))
            .RequireAuthorization(BrowserAccess.Policy);

        app.MapGet(Protocol.Routes.AgentDownload, (DownloadStore downloads) =>
                File.Exists(downloads.AgentPath)
                    ? Results.File(downloads.AgentPath, "application/vnd.microsoft.portable-executable", DownloadStore.AgentFileName)
                    : Results.NotFound())
            .RequireAuthorization(BrowserAccess.Policy);
    }
}
