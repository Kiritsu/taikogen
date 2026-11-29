using Microsoft.AspNetCore.Mvc.RazorPages;
using TaikoMapper.Web.Access;

namespace TaikoMapper.Web.Pages;

/// <summary>The generator page. Everything after the first render happens in js/app.js (API + hub).</summary>
public sealed class IndexModel : PageModel
{
    /// <summary>Makes sure the browser has its workspace cookie before the page's hub connects.</summary>
    public void OnGet() => Workspace.Of(HttpContext);
}
