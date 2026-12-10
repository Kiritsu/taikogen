using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.SignalR.Client;
using NUnit.Framework;
using TaikoMapper.Remote;
using TaikoMapper.Web.Jobs;

namespace TaikoMapper.Web.Tests;

public class AnalysisTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Test]
    public async Task A_song_goes_from_the_page_to_the_pc_and_its_analysis_comes_back()
    {
        using var site = new TestSite();
        var workspace = TestSite.NewWorkspace();
        using var browser = site.Browser(workspace);
        var token = await site.PairAsync(browser);

        var online = Signal<AgentStatus>();
        var progress = Signal<JobProgress>();
        var finished = Signal<JobResult>();
        await using var page = site.PageHub(workspace);
        page.On<AgentStatus>(Protocol.ToBrowser.Agent, status => { if (status.Online) online.TrySetResult(status); });
        page.On<JobProgress>(Protocol.ToBrowser.Progress, p => progress.TrySetResult(p));
        page.On<JobResult>(Protocol.ToBrowser.Finished, r => finished.TrySetResult(r));
        await page.StartAsync();

        var analyze = Signal<AnalysisAssignment>();
        var assign = Signal<JobAssignment>();
        await using var agent = site.AgentHub(token);
        agent.On<AnalysisAssignment>(Protocol.ToAgent.Analyze, a => analyze.TrySetResult(a));
        agent.On<JobAssignment>(Protocol.ToAgent.Assign, a => assign.TrySetResult(a));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);
        Assert.That((await online.Task.WaitAsync(Wait)).Agent!.Can(Protocol.Features.Analysis), Is.True, "the page sees what the PC can do");

        byte[] song = [1, 2, 3];
        using var started = await TestSite.PostAnalysisAsync(browser, song, new AnalysisRequest(Bpm: 185));
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK), await started.Content.ReadAsStringAsync());
        var jobId = (await started.Content.ReadFromJsonAsync<JobEndpoints.Started>())!.JobId;

        var assignment = await analyze.Task.WaitAsync(Wait);
        Assert.Multiple(() =>
        {
            Assert.That(assignment.JobId, Is.EqualTo(jobId));
            Assert.That(assignment.Request, Is.EqualTo(new AnalysisRequest(Bpm: 185)));
            Assert.That(assignment.AudioExtension, Is.EqualTo(".ogg"));
            Assert.That(assign.Task.IsCompleted, Is.False, "it isn't sent as a mapset");
        });

        using var agentHttp = site.Agent(token);
        Assert.That(await agentHttp.GetByteArrayAsync(Protocol.Routes.JobAudio(jobId)), Is.EqualTo(song), "the PC gets the song");
        await agent.InvokeAsync(Protocol.FromAgent.Progress, new JobProgress(jobId, JobStage.Analyzing));
        Assert.That((await progress.Task.WaitAsync(Wait)).Stage, Is.EqualTo(JobStage.Analyzing), "the page sees the progress");

        var json = """{"durationMs":1000}"""u8.ToArray();
        using (var uploaded = await agentHttp.PutAsync(Protocol.Routes.JobUpload(jobId), new ByteArrayContent(json)))
            uploaded.EnsureSuccessStatusCode();
        await agent.InvokeAsync(Protocol.FromAgent.Finish, new JobResult(jobId, [], 0.8));
        Assert.That((await finished.Task.WaitAsync(Wait)).JobId, Is.EqualTo(jobId));

        using var result = await browser.GetAsync(Protocol.Routes.AnalysisResult(jobId));
        var view = await browser.GetFromJsonAsync<AnalysisView>(Protocol.Routes.Analysis(jobId), TestSite.Json);
        using var stranger = site.Browser(TestSite.NewWorkspace());
        using var stolen = await stranger.GetAsync(Protocol.Routes.AnalysisResult(jobId));
        using var asOsz = await browser.GetAsync($"/api/jobs/{jobId}/result");
        var mapsets = await browser.GetFromJsonAsync<List<JobView>>(Protocol.Routes.Jobs, TestSite.Json);
        Assert.Multiple(async () =>
        {
            Assert.That(await result.Content.ReadAsByteArrayAsync(), Is.EqualTo(json), "the page gets the report");
            Assert.That(result.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/json"));
            Assert.That(view!.Stage, Is.EqualTo(JobStage.Done));
            Assert.That(stolen.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another browser can't");
            Assert.That(asOsz.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "it isn't a mapset");
            Assert.That(mapsets, Is.Empty, "nor listed with them");
        });
    }

    [Test]
    public async Task An_analysis_needs_an_agent_that_can_analyse()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        using var offline = await TestSite.PostAnalysisAsync(browser, [1], null);

        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.OldInfo, (string?)null);
        using var old = await TestSite.PostAnalysisAsync(browser, [1], null);

        Assert.Multiple(async () =>
        {
            Assert.That(offline.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(old.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await old.Content.ReadAsStringAsync(), Does.Contain("too old"));
        });
    }

    [Test]
    public async Task A_pc_works_on_one_song_at_a_time()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);

        using var mapset = await TestSite.PostJobAsync(browser, [1], TestSite.Request);
        using var analysis = await TestSite.PostAnalysisAsync(browser, [1], null);

        Assert.Multiple(() =>
        {
            Assert.That(mapset.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(analysis.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        });
    }

    [TestCase("""{"bpm":5}""")]
    [TestCase("""{"offsetMs":1e12}""")]
    [TestCase("not json")]
    public async Task Timing_set_by_hand_is_checked(string request)
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent([1]), "audio", "song.mp3");
        form.Add(new StringContent(request, Encoding.UTF8), "request");
        using var response = await browser.PostAsync(Protocol.Routes.Analyses, form);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
