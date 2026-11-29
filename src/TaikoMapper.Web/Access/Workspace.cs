using System.Security.Cryptography;

namespace TaikoMapper.Web.Access;

/// <summary>
/// Who a browser is: a random id in a long-lived, HTTP-only cookie. Each browser has its own workspace — its paired
/// PCs and its jobs — so friends sharing the site's password don't see each other's. There are no accounts: another
/// browser is another workspace (pair the PC again there).
/// </summary>
public static class Workspace
{
    public const string CookieName = "taiko.workspace";
    private const int IdLength = 32;

    /// <summary>The browser's workspace, created (and its cookie set) on first visit.</summary>
    public static string Of(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (Existing(context) is { } id)
            return id;
        if (context.Items[CookieName] is string created)
            return created;

        created = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(IdLength / 2));
        context.Items[CookieName] = created;
        context.Response.Cookies.Append(CookieName, created, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
            MaxAge = TimeSpan.FromDays(400),
        });
        return created;
    }

    /// <summary>The browser's workspace if its cookie is there (hub connections can't set cookies).</summary>
    public static string? Existing(HttpContext? context) =>
        context?.Request.Cookies[CookieName] is { Length: IdLength } id && id.All(char.IsAsciiHexDigitLower) ? id : null;
}
