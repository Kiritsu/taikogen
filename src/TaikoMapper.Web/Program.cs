using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using TaikoMapper.Remote;
using TaikoMapper.Web;
using TaikoMapper.Web.Access;
using TaikoMapper.Web.Agents;
using TaikoMapper.Web.Browser;
using TaikoMapper.Web.Files;
using TaikoMapper.Web.Jobs;

// `dotnet TaikoMapper.Web.dll hash-password` reads a password on stdin and prints its hash, for Access__PasswordHash.
if (args is ["hash-password", ..])
{
    var password = Console.In.ReadLine() ?? "";
    if (password.Length < AccessPassword.MinimumLength)
    {
        Console.Error.WriteLine($"The password needs at least {AccessPassword.MinimumLength} characters.");
        return 1;
    }

    Console.WriteLine(AccessPassword.Hash(password));
    return 0;
}

var builder = WebApplication.CreateBuilder(args);
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;

// The data folder: paired PCs, sign-in keys, jobs' files (Storage:DataPath; default %LOCALAPPDATA%/TaikoMapper/web).
var dataPath = Path.GetFullPath(builder.Configuration["Storage:DataPath"] is { Length: > 0 } configured
    ? configured
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TaikoMapper", "web"));
Directory.CreateDirectory(dataPath);
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));
builder.Services.PostConfigure<StorageOptions>(options => options.DataPath = dataPath);

// Sign-in cookies survive restarts: their keys live next to the data.
builder.Services.AddDataProtection()
    .SetApplicationName("TaikoMapper.Web")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataPath, "keys")));

var access = new AccessPassword(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(access);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<PairingThrottle>();
builder.Services.AddSingleton<PairingCodes>();
builder.Services.AddSingleton<AgentRegistry>();
builder.Services.AddSingleton<JobStore>();
builder.Services.AddHostedService<JobCleanup>();
builder.Services.AddSingleton<ModelStore>();
builder.Services.AddSingleton<DownloadStore>();

// Pages: the site's password, then a cookie. Agents: the token they got when pairing.
builder.Services.AddAuthentication(AccessPassword.Scheme)
    .AddCookie(AccessPassword.Scheme, options =>
    {
        options.Cookie.Name = "taiko.access";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/login";
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        // The API and the hub answer 401; only pages are sent to the sign-in page.
        options.Events.OnRedirectToLogin = context =>
        {
            if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/hubs"))
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else
                context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    })
    .AddScheme<AuthenticationSchemeOptions, AgentToken>(AgentToken.SchemeName, null);

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(BrowserAccess.Policy, policy => policy
        .AddAuthenticationSchemes(AccessPassword.Scheme)
        .RequireAssertion(context => access.IsOpen || context.User.Identity?.IsAuthenticated == true));
    options.AddPolicy(AgentToken.Policy, policy => policy
        .AddAuthenticationSchemes(AgentToken.SchemeName)
        .RequireAuthenticatedUser());
});

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AuthorizeFolder("/", BrowserAccess.Policy);
    options.Conventions.AllowAnonymousToPage("/Login");
});
builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = 64 * 1024)
    .AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Behind a reverse proxy on the same machine: trust its X-Forwarded-* headers (https, host) from loopback.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost);

var app = builder.Build();

app.Logger.LogInformation(access.IsOpen
    ? "No Access__PasswordHash is set: the site is open to everyone."
    : "Access__PasswordHash is set: visitors sign in with the site's password.");

app.UseForwardedHeaders();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();
app.MapHub<BrowserHub>(Protocol.Routes.BrowserHub);
app.MapHub<AgentHub>(Protocol.Routes.AgentHub);
app.MapAgentEndpoints();
app.MapJobEndpoints();
app.MapFileEndpoints();

app.Run();
return 0;

/// <summary>The site's entry point (public for the integration tests).</summary>
public partial class Program;
