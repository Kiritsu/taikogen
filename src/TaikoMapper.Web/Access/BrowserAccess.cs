namespace TaikoMapper.Web.Access;

/// <summary>Who may use the page, its API and its hub: anyone signed in with the site's password (or anyone, when the site is open).</summary>
public static class BrowserAccess
{
    public const string Policy = "Browser";

    /// <summary>
    /// Requests that change something must carry this header. Browsers only add custom headers to cross-site requests
    /// after a CORS preflight this site never grants, so a page elsewhere can't post here with a visitor's cookies.
    /// </summary>
    public const string RequiredHeader = "X-Taiko";

    /// <summary>Refuses (403) a request without <see cref="RequiredHeader"/>.</summary>
    public static RouteHandlerBuilder RequireSameOrigin(this RouteHandlerBuilder builder) =>
        builder.AddEndpointFilter(async (context, next) =>
            context.HttpContext.Request.Headers.ContainsKey(RequiredHeader)
                ? await next(context)
                : Results.Problem($"Missing the {RequiredHeader} header.", statusCode: StatusCodes.Status403Forbidden));
}
