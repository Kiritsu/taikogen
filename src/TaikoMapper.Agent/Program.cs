using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using TaikoMapper.Agent;
using TaikoMapper.Ml.Model;
using TaikoMapper.Ml.Runtime;
using TaikoMapper.Remote;

// taikomapper-agent: double-click it (it asks for the pairing code the first time), or run it with options.
// Pairs with the website once, remembers it, then stays connected, runs the jobs sent from it and opens each
// finished mapset in osu!.

// Started by a double-click, the console window closes with the program: keep it open to show how it ended.
var ownWindow = ConsoleWindow.IsOwn();
var exitCode = await RunAgentAsync(args);
if (ownWindow)
{
    Console.WriteLine();
    Console.Write("Press Enter to close this window.");
    Console.ReadLine();
}
return exitCode;

static async Task<int> RunAgentAsync(string[] args)
{
    var options = AgentOptions.Parse(args);
    if (options is null)
    {
        Console.WriteLine("""
            taikomapper-agent — generates osu!taiko mapsets on this PC for the TaikoMapper website

              Double-click it: the first time it asks for the pairing code shown on the website.
              Or: taikomapper-agent [--server <url>] [--pair <code>] [options]

              --server <url>   the website (built into the agent you downloaded from it)
              --pair <code>    the pairing code shown on the website (valid 10 minutes, once)
              --name <name>    how this PC appears on the website (default: the computer's name)
              --model <path>   use a model on this PC (model.dat, with model.dat.json next to it)
              --site-model     go back to the website's model (the default)
              --no-import      don't open finished mapsets in osu! (they're still kept in Downloads\TaikoMapper)
              --import         open them again (the default)
            """);
        return 1;
    }

    var settingsPath = AgentSettings.DefaultPath;
    var name = options.Name ?? Environment.MachineName;
    var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";
    Console.WriteLine($"TaikoMapper agent {version}");

    try
    {
        var settings = AgentSettings.Load(settingsPath);
        if (options.Model is not null)
            settings.ModelPath = Path.GetFullPath(options.Model);
        if (options.SiteModel)
            settings.ModelPath = null;
        if (options.Import is { } import)
            settings.ImportIntoOsu = import;

        var server = options.Server ?? settings.Server ?? AgentSettings.BuiltInServer ?? Ask("The website's address (e.g. https://taiko.example.com): ");
        if (!Uri.TryCreate(server.TrimEnd('/'), UriKind.Absolute, out var serverUri) || serverUri.Scheme is not ("https" or "http"))
            throw new ArgumentException($"'{server}' isn't a website address.");
        if (settings.Server is not null && !string.Equals(settings.Server, serverUri.ToString().TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            settings.Token = null; // another site: pair again
        settings.Server = serverUri.ToString().TrimEnd('/');

        using var http = new HttpClient { BaseAddress = new Uri(settings.Server), Timeout = TimeSpan.FromMinutes(10) };
        if (options.Pair is not null)
            await PairAsync(settings, http, options.Pair, name);
        await EnsurePairedAsync(settings, http, name, settingsPath);
        settings.Save(settingsPath);

        return await ServeAsync(settings, http, name, version);
    }
    catch (Exception ex)
    {
        // Whatever went wrong, say it: a double-clicked window must not vanish without the reason.
        Console.Error.WriteLine($"error: {ex.Message}");
        return 1;
    }
}

// The website may be restarting (an update) or the network down: wait for it rather than quit.
static async Task<T> WhileUnreachableAsync<T>(Func<Task<T>> action, CancellationToken stop)
{
    var delay = TimeSpan.FromSeconds(2);
    while (true)
    {
        try
        {
            return await action();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is null || (int)ex.StatusCode >= 500)
        {
            Console.WriteLine($"Can't reach the website ({ex.Message}); retrying in {delay.TotalSeconds:F0} s…");
            await Task.Delay(delay, stop);
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }
}

// Progress is only informative: while the hub reconnects, a step is dropped rather than failing the job.
static void ReportProgress(HubConnection hub, JobProgress progress)
{
    try
    {
        hub.SendAsync(Protocol.FromAgent.Progress, progress).GetAwaiter().GetResult();
    }
    catch (Exception)
    {
        // dropped: the next step (or the final result) still gets through once reconnected
    }
}

static string Ask(string question)
{
    if (Console.IsInputRedirected)
        throw new InvalidOperationException($"Missing: {question.TrimEnd(' ', ':')} (see --help).");
    Console.Write(question);
    return Console.ReadLine()?.Trim() ?? "";
}

static async Task PairAsync(AgentSettings settings, HttpClient http, string code, string name)
{
    using var response = await http.PostAsJsonAsync(Protocol.Routes.Pair, new { code, name });
    if (!response.IsSuccessStatusCode)
    {
        var problem = await ReadProblemAsync(response);
        throw new InvalidOperationException(problem ?? $"The site refused the pairing ({(int)response.StatusCode}).");
    }

    var paired = await response.Content.ReadFromJsonAsync<PairedBody>() ?? throw new InvalidOperationException("The site sent no token.");
    settings.Token = paired.Token;
    settings.AgentId = paired.AgentId;
    Console.WriteLine($"Paired with {settings.Server}.");
}

// Checks the saved token with a cheap request (401 = the site doesn't know this PC); asks for a code until paired.
static async Task EnsurePairedAsync(AgentSettings settings, HttpClient http, string name, string settingsPath)
{
    for (var attempt = 0; ; attempt++)
    {
        if (settings.Token is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
            var status = await WhileUnreachableAsync(async () =>
            {
                using var probe = await http.GetAsync(Protocol.Routes.Model);
                return (int)probe.StatusCode >= 500
                    ? throw new HttpRequestException($"The website answered {(int)probe.StatusCode}.", null, probe.StatusCode)
                    : probe.StatusCode;
            }, CancellationToken.None);
            if (status != HttpStatusCode.Unauthorized)
                return;
            Console.WriteLine("The website doesn't know this PC (any more): it needs a new pairing code.");
            settings.Token = null;
        }

        if (attempt >= 3)
            throw new InvalidOperationException("Not paired.");
        var code = Ask("Pairing code from the website (\"Get a pairing code\"): ");
        try
        {
            await PairAsync(settings, http, code, name);
            settings.Save(settingsPath);
        }
        catch (InvalidOperationException ex)
        {
            Console.WriteLine(ex.Message);
        }
    }
}

static async Task<LoadedModel> LoadModelAsync(AgentSettings settings, HttpClient http, LoadedModel? current, CancellationToken cancellationToken)
{
    string path, label;
    if (settings.ModelPath is { } local)
    {
        if (!File.Exists(local))
            throw new ArgumentException($"The model {local} doesn't exist (run with --site-model to use the website's).");
        (path, label) = (local, Path.GetFileName(local));
    }
    else
    {
        var (weights, version) = await new ModelSync(http, ModelSync.DefaultCacheRoot).EnsureAsync(Console.WriteLine, cancellationToken);
        (path, label) = (weights, $"site model {version[..8]}");
    }

    if (current is not null && current.Path == path)
        return current;
    Console.WriteLine($"Loading the model ({label})…");
    return new LoadedModel(path, label, StyleModelIo.LoadConfig(path), StyleModelRuntime.Load(path));
}

static async Task<int> ServeAsync(AgentSettings settings, HttpClient http, string name, string version)
{
    using var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        Console.WriteLine("Stopping…");
        stop.Cancel();
    };

    var model = await WhileUnreachableAsync(() => LoadModelAsync(settings, http, null, stop.Token), stop.Token);
    AgentInfo Info() => new(Protocol.Version, name, version, model.Label, [.. model.Config.Authors.Keys], [Protocol.Features.Analysis, Protocol.Features.Timing, Protocol.Features.Maps]);

    var hub = new HubConnectionBuilder()
        .WithUrl(new Uri(new Uri(settings.Server!), Protocol.Routes.AgentHub), o => o.AccessTokenProvider = () => Task.FromResult(settings.Token))
        .WithAutomaticReconnect(new RetryForever())
        .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()))
        .Build();

    // Mapsets (JobAssignment) and analyses (AnalysisAssignment), one at a time in the order they came.
    var jobs = Channel.CreateUnbounded<object>();
    string? running = null;

    hub.On<JobAssignment>(Protocol.ToAgent.Assign, assignment => jobs.Writer.TryWrite(assignment));
    hub.On<AnalysisAssignment>(Protocol.ToAgent.Analyze, assignment => jobs.Writer.TryWrite(assignment));
    hub.Reconnecting += _ =>
    {
        Console.WriteLine("Lost the website, reconnecting…");
        return Task.CompletedTask;
    };
    hub.Reconnected += async _ =>
    {
        Console.WriteLine("Reconnected.");
        await hub.InvokeAsync(Protocol.FromAgent.Hello, Info(), running);
    };
    // Reconnection only gives up when the website no longer knows this PC (RetryForever).
    var forgotten = false;
    hub.Closed += error =>
    {
        if (!stop.IsCancellationRequested)
        {
            forgotten = true;
            Console.Error.WriteLine(error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                ? "error: the website doesn't know this PC any more: run the agent again to pair it."
                : $"error: lost the website ({error?.Message}).");
            stop.Cancel();
        }
        return Task.CompletedTask;
    };

    if (!await ConnectAsync(hub, stop.Token))
        return 1;
    await hub.InvokeAsync(Protocol.FromAgent.Hello, Info(), (string?)null, stop.Token);
    Console.WriteLine($"Connected to {settings.Server} as \"{name}\". Generate from the website; this window does the work (Ctrl+C to stop).");

    var runner = new JobRunner(http, Console.WriteLine);
    try
    {
        await foreach (var work in jobs.Reader.ReadAllAsync(stop.Token))
        {
            if (work is AnalysisAssignment analysis)
            {
                running = analysis.JobId;
                await AnalyzeAsync(hub, runner, analysis, stop.Token);
                running = null;
                continue;
            }

            var assignment = (JobAssignment)work;
            running = assignment.JobId;
            var request = assignment.Request;
            Console.WriteLine();
            Console.WriteLine($"{request.Artist} - {request.Title}: {request.Difficulties.Count} difficulties");
            if (request.Bpm is not null || request.OffsetMs is not null)
                Console.WriteLine($"Timing set by hand: {(request.Bpm is { } bpm ? $"{bpm:0.##} BPM" : "BPM detected")}, {(request.OffsetMs is { } offset ? $"offset {offset:0.##} ms" : "offset detected")}");
            try
            {
                // A model retrained on the website since the last job is picked up here.
                var latest = await LoadModelAsync(settings, http, model, stop.Token);
                if (!ReferenceEquals(latest, model))
                {
                    model = latest;
                    await hub.InvokeAsync(Protocol.FromAgent.Hello, Info(), running, stop.Token);
                }

                var outcome = await runner.RunAsync(
                    assignment,
                    model,
                    progress => ReportProgress(hub, progress),
                    OsuImport.DefaultFolder,
                    stop.Token);
                await hub.InvokeAsync(Protocol.FromAgent.Finish, outcome.Result, stop.Token);

                Console.WriteLine($"Done in {outcome.Result.Seconds:F1} s." + (outcome.KeptOsz is { } saved ? $" Saved to {saved}" : ""));
                if (settings.ImportIntoOsu && outcome.KeptOsz is { } kept)
                {
                    Console.WriteLine(OsuImport.Open(kept)
                        ? "Opened it in osu! (it imports the mapset)."
                        : "Nothing on this PC opens .osz files: import it from osu! (or turn this off with --no-import).");
                }
            }
            // Only Ctrl+C stops the agent: a timeout or a dropped connection (also cancellations) just fails this job.
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                Console.Error.WriteLine($"The job failed: {ex.Message}");
                try
                {
                    await hub.InvokeAsync(Protocol.FromAgent.Fail, assignment.JobId, ex.Message, stop.Token);
                }
                catch (Exception) when (!stop.IsCancellationRequested)
                {
                    // The website is unreachable: it fails the job by itself once it hears nothing more.
                }
            }
            finally
            {
                running = null;
            }
        }
    }
    catch (OperationCanceledException)
    {
        // Ctrl+C
    }

    await hub.DisposeAsync();
    Console.WriteLine("Stopped.");
    return forgotten ? 1 : 0;
}

// An analysis for the website's analysis page: quick, and nothing is kept on this PC.
static async Task AnalyzeAsync(HubConnection hub, JobRunner runner, AnalysisAssignment assignment, CancellationToken stop)
{
    Console.WriteLine();
    Console.WriteLine(assignment.Maps > 0
        ? $"Analysing a song for the website, with {assignment.Maps} map{(assignment.Maps == 1 ? "" : "s")} to compare with…"
        : "Analysing a song for the website…");
    try
    {
        var outcome = await runner.AnalyzeAsync(assignment, progress => ReportProgress(hub, progress), stop);
        await hub.InvokeAsync(Protocol.FromAgent.Finish, outcome.Result, stop);
        var report = outcome.Report;
        var tempo = string.Join(", ", report.Timing.Segments.Select(s => $"{s.Bpm:0.##} BPM"));
        Console.WriteLine($"Done in {outcome.Result.Seconds:F1} s: {tempo}, {report.Onsets.Count} onsets.");
    }
    // As for mapsets: only Ctrl+C stops the agent; anything else fails this analysis.
    catch (Exception ex) when (!stop.IsCancellationRequested)
    {
        Console.Error.WriteLine($"The analysis failed: {ex.Message}");
        try
        {
            await hub.InvokeAsync(Protocol.FromAgent.Fail, assignment.JobId, ex.Message, stop);
        }
        catch (Exception) when (!stop.IsCancellationRequested)
        {
            // The website is unreachable: it fails the job by itself once it hears nothing more.
        }
    }
}

// The first connection: retried until it works (the website may be restarting).
static async Task<bool> ConnectAsync(HubConnection hub, CancellationToken stop)
{
    var delay = TimeSpan.FromSeconds(2);
    while (!stop.IsCancellationRequested)
    {
        try
        {
            await hub.StartAsync(stop);
            return true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            Console.Error.WriteLine("error: the website doesn't know this PC any more: run the agent again to pair it.");
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            Console.WriteLine($"Can't reach the website ({ex.Message}); retrying in {delay.TotalSeconds:F0} s…");
            try
            {
                await Task.Delay(delay, stop);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }
    return false;
}

static async Task<string?> ReadProblemAsync(HttpResponseMessage response)
{
    try
    {
        return (await response.Content.ReadFromJsonAsync<ProblemBody>())?.Detail;
    }
    catch (System.Text.Json.JsonException)
    {
        return null;
    }
}

/// <summary>The command line: everything optional.</summary>
internal sealed record AgentOptions(string? Server, string? Pair, string? Model, string? Name, bool SiteModel, bool? Import)
{
    public static AgentOptions? Parse(string[] args)
    {
        string? server = null, pair = null, model = null, name = null;
        var siteModel = false;
        bool? import = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--site-model": siteModel = true; continue;
                case "--import": import = true; continue;
                case "--no-import": import = false; continue;
            }

            if (i + 1 >= args.Length)
                return null;
            switch (args[i])
            {
                case "--server": server = args[++i]; break;
                case "--pair": pair = args[++i]; break;
                case "--model": model = args[++i]; break;
                case "--name": name = args[++i]; break;
                default: return null;
            }
        }
        return new AgentOptions(server, pair, model, name, siteModel, import);
    }
}

/// <summary>
/// Reconnects forever — every few seconds at first, then every 30 s — unless the website answers 401: it no longer knows
/// this PC (forgotten on the page), and retrying can't help.
/// </summary>
internal sealed class RetryForever : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
        retryContext.RetryReason is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
            ? null
            : TimeSpan.FromSeconds(Math.Min(30, 2 * (retryContext.PreviousRetryCount + 1)));
}

/// <summary>Whether this program has the console window to itself — i.e. it was started by a double-click.</summary>
internal static partial class ConsoleWindow
{
    public static bool IsOwn()
    {
        if (!OperatingSystem.IsWindows())
            return false;
        var processes = new uint[2];
        return GetConsoleProcessList(processes, (uint)processes.Length) == 1;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);
}

internal sealed record PairedBody(string Token, string AgentId);

internal sealed record ProblemBody(string? Title, string? Detail);
