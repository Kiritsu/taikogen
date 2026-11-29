using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;
using NUnit.Framework;
using TaikoMapper.Remote;
using TaikoMapper.Web.Jobs;

namespace TaikoMapper.Web.Tests;

public class RelayTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Test]
    public async Task A_job_goes_from_the_page_to_the_pc_and_its_osz_comes_back()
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

        var assigned = Signal<JobAssignment>();
        await using var agent = site.AgentHub(token);
        agent.On<JobAssignment>(Protocol.ToAgent.Assign, a => assigned.TrySetResult(a));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);
        Assert.That((await online.Task.WaitAsync(Wait)).Agent!.Name, Is.EqualTo("test pc"), "the page sees the PC");

        byte[] song = [1, 2, 3, 4, 5];
        using var started = await TestSite.PostJobAsync(browser, song, TestSite.Request);
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK), await started.Content.ReadAsStringAsync());
        var jobId = (await started.Content.ReadFromJsonAsync<JobEndpoints.Started>())!.JobId;

        var assignment = await assigned.Task.WaitAsync(Wait);
        Assert.Multiple(() =>
        {
            Assert.That(assignment.JobId, Is.EqualTo(jobId));
            Assert.That(assignment.Request.Title, Is.EqualTo("Song"));
            Assert.That(assignment.AudioExtension, Is.EqualTo(".mp3"));
        });

        using var agentHttp = site.Agent(token);
        Assert.That(await agentHttp.GetByteArrayAsync(Protocol.Routes.JobAudio(jobId)), Is.EqualTo(song), "the PC gets the song");

        await agent.InvokeAsync(Protocol.FromAgent.Progress, new JobProgress(jobId, JobStage.Attempt, 0, 1, "Oni", 2, 4.9));
        Assert.That((await progress.Task.WaitAsync(Wait)).StarRating, Is.EqualTo(4.9), "the page sees the progress");

        byte[] osz = [9, 8, 7];
        using (var uploaded = await agentHttp.PutAsync(Protocol.Routes.JobUpload(jobId), new ByteArrayContent(osz)))
            uploaded.EnsureSuccessStatusCode();
        await agent.InvokeAsync(Protocol.FromAgent.Finish, new JobResult(jobId, [new DifficultyResult("Oni", 4.8, 4.9, 500, false)], 1.5));
        Assert.That((await finished.Task.WaitAsync(Wait)).Difficulties[0].StarRating, Is.EqualTo(4.9));

        using var download = await browser.GetAsync($"/api/jobs/{jobId}/result");
        using var stranger = site.Browser(TestSite.NewWorkspace());
        using var stolen = await stranger.GetAsync($"/api/jobs/{jobId}/result");
        using var strangerAudio = await site.Agent("not-a-token").GetAsync(Protocol.Routes.JobAudio(jobId));
        Assert.Multiple(async () =>
        {
            Assert.That(await download.Content.ReadAsByteArrayAsync(), Is.EqualTo(osz), "the page gets the .osz");
            Assert.That(download.Content.Headers.ContentDisposition?.FileName?.Trim('"'), Is.EqualTo("Band - Song.osz"));
            Assert.That(stolen.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another browser can't");
            Assert.That(strangerAudio.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "nor an unknown PC");
        });
    }

    [Test]
    public async Task A_job_needs_a_connected_pc()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());

        using var response = await TestSite.PostJobAsync(browser, [1], TestSite.Request);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }

    [Test]
    public async Task One_job_at_a_time_per_browser()
    {
        using var site = new TestSite();
        var workspace = TestSite.NewWorkspace();
        using var browser = site.Browser(workspace);
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);

        using var first = await TestSite.PostJobAsync(browser, [1], TestSite.Request);
        using var second = await TestSite.PostJobAsync(browser, [1], TestSite.Request);

        Assert.Multiple(() =>
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        });
    }

    [TestCase("song.flac")]
    [TestCase("song")]
    public async Task Only_songs_the_mapper_decodes_are_accepted(string fileName)
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());

        using var response = await TestSite.PostJobAsync(browser, [1], TestSite.Request, fileName);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task A_pairing_code_works_once()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        var code = await TestSite.GetCodeAsync(browser);
        using var anonymous = site.CreateClient();

        using var first = await anonymous.PostAsJsonAsync(Protocol.Routes.Pair, new { code, name = "pc" });
        using var again = await anonymous.PostAsJsonAsync(Protocol.Routes.Pair, new { code, name = "pc" });

        Assert.Multiple(() =>
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        });
    }

    [Test]
    public async Task Forgetting_a_pc_revokes_its_token()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        var token = await site.PairAsync(browser);
        var agents = await browser.GetFromJsonAsync<Agents.AgentEndpoints.AgentsView>("/api/agents");

        using var forget = await browser.DeleteAsync($"/api/agents/{agents!.Paired.Single().Id}");
        await using var agent = site.AgentHub(token);

        Assert.That(forget.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(async () => await agent.StartAsync(), Throws.InstanceOf<HttpRequestException>());
    }

    [Test]
    public async Task Changes_need_the_page_header()
    {
        using var site = new TestSite();
        using var client = site.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });
        client.DefaultRequestHeaders.Add("Cookie", $"taiko.workspace={TestSite.NewWorkspace()}");

        using var response = await client.PostAsync("/api/pairing", null);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    private static TaskCompletionSource<T> Signal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
