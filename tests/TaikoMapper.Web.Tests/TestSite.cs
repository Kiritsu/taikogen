using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using TaikoMapper.Remote;
using TaikoMapper.Web.Agents;

namespace TaikoMapper.Web.Tests;

/// <summary>The site in memory with its own data folder; open unless given a password (Development unless told otherwise).</summary>
internal sealed class TestSite(string? password = null, string? environment = null) : WebApplicationFactory<Program>
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static readonly JobRequest Request = new(
        "Song", "Band", "Friend", "", "", [new DifficultySpec("Oni", 4.8)]);

    public static readonly AgentInfo Info = new(Protocol.Version, "test pc", "0.1.0", "model.dat", ["alice", "bob"], [Protocol.Features.Analysis, Protocol.Features.Timing, Protocol.Features.Maps]);

    /// <summary>An agent from before analyses: it says nothing about features.</summary>
    public static readonly AgentInfo OldInfo = new(Protocol.Version, "old pc", "0.1.0", "model.dat", ["alice"]);

    public string DataPath { get; } = Path.Combine(Path.GetTempPath(), $"taiko-web-{Guid.NewGuid():N}");

    public static string NewWorkspace() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment ?? (password is null ? "Development" : "Production"));
        builder.UseSetting("Storage:DataPath", DataPath);
        if (password is not null)
            builder.UseSetting("Access:Password", password);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            Directory.Delete(DataPath, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    /// <summary>A page's HTTP calls: its workspace cookie and the header the API wants.</summary>
    public HttpClient Browser(string workspace)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("Cookie", $"taiko.workspace={workspace}");
        client.DefaultRequestHeaders.Add("X-Taiko", "1");
        return client;
    }

    /// <summary>An agent's HTTP calls, with its token.</summary>
    public HttpClient Agent(string token)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public HubConnection Hub(string path, Action<HttpConnectionOptions> configure) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(Server.BaseAddress, path), options =>
            {
                options.Transports = HttpTransportType.LongPolling;
                options.HttpMessageHandlerFactory = _ => Server.CreateHandler();
                configure(options);
            })
            .AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
            .Build();

    public HubConnection PageHub(string workspace) =>
        Hub(Protocol.Routes.BrowserHub, options => options.Headers["Cookie"] = $"taiko.workspace={workspace}");

    public HubConnection AgentHub(string token) =>
        Hub(Protocol.Routes.AgentHub, options => options.AccessTokenProvider = () => Task.FromResult<string?>(token));

    /// <summary>Gets a code on the page and pairs an agent with it; returns the agent's token.</summary>
    public async Task<string> PairAsync(HttpClient browser)
    {
        var code = await GetCodeAsync(browser);
        using var anonymous = CreateClient();
        using var response = await anonymous.PostAsJsonAsync(Protocol.Routes.Pair, new { code, name = "test pc" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AgentEndpoints.PairResponse>())!.Token;
    }

    public static async Task<string> GetCodeAsync(HttpClient browser)
    {
        using var response = await browser.PostAsync("/api/pairing", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AgentEndpoints.PairingCode>())!.Code;
    }

    public static async Task<HttpResponseMessage> PostAnalysisAsync(
        HttpClient browser, byte[] song, AnalysisRequest? request, string fileName = "Band - Song.ogg", IReadOnlyList<(string Name, byte[] Bytes)>? maps = null)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(song), "audio", fileName);
        if (request is not null)
            form.Add(new StringContent(JsonSerializer.Serialize(request, Json)), "request");
        foreach (var (name, bytes) in maps ?? [])
            form.Add(new ByteArrayContent(bytes), "map", name);
        return await browser.PostAsync(Protocol.Routes.Analyses, form);
    }

    public static async Task<HttpResponseMessage> PostJobAsync(HttpClient browser, byte[] song, JobRequest request, string fileName = "Band - Song.mp3")
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(song), "audio", fileName);
        form.Add(new StringContent(JsonSerializer.Serialize(request, Json)), "request");
        return await browser.PostAsync(Protocol.Routes.Jobs, form);
    }
}
