using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TaikoMapper.Web.Access;

namespace TaikoMapper.Web.Pages;

/// <summary>Signs a visitor in with the site's shared password.</summary>
public sealed class LoginModel(AccessPassword access, LoginThrottle throttle) : PageModel
{
    [BindProperty]
    public string Password { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public string? ReturnUrl { get; set; }

    public string? Error { get; private set; }

    public bool Configured => access.IsConfigured;

    public IActionResult OnGet() => access.IsOpen ? Redirect("/") : Page();

    public async Task<IActionResult> OnPostAsync()
    {
        if (access.IsOpen)
            return Redirect("/");

        if (throttle.Blocked(HttpContext) is { } wait)
        {
            Error = $"Too many attempts: try again in {Math.Ceiling(wait.TotalMinutes)} min.";
            return Page();
        }

        if (!access.Verify(Password))
        {
            throttle.Failed(HttpContext);
            Error = "Wrong password.";
            return Page();
        }

        throttle.Succeeded(HttpContext);
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "friend")], AccessPassword.Scheme);
        await HttpContext.SignInAsync(AccessPassword.Scheme, new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
        return LocalRedirect(Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : "/");
    }
}
