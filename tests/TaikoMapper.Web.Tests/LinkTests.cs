using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using NUnit.Framework;
using TaikoMapper.Remote;
using TaikoMapper.Web.Jobs;

namespace TaikoMapper.Web.Tests;

/// <summary>Mapsets from a link to the song (a YouTube video) instead of the song itself.</summary>
public class LinkTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private const string Link = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";

    private static readonly AgentInfo LinkInfo = TestSite.Info with
    {
        Features = [.. TestSite.Info.Features!, Protocol.Features.Links],
    };

    [Test]
    public async Task A_job_from_a_link_reaches_the_pc_without_a_song_and_takes_the_names_the_pc_found()
    {
        using var site = new TestSite();
        var workspace = TestSite.NewWorkspace();
        using var browser = site.Browser(workspace);
        var token = await site.PairAsync(browser);

        var named = new TaskCompletionSource<JobProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var page = site.PageHub(workspace);
        page.On<JobProgress>(Protocol.ToBrowser.Progress, p => { if (p.Title is not null) named.TrySetResult(p); });
        await page.StartAsync();

        var assigned = new TaskCompletionSource<JobAssignment>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var agent = site.AgentHub(token);
        agent.On<JobAssignment>(Protocol.ToAgent.Assign, a => assigned.TrySetResult(a));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, LinkInfo, (string?)null);

        // Title and artist left empty: the PC names the song after its video.
        var request = TestSite.Request with { Title = "", Artist = "", SongUrl = Link };
        using var started = await PostLinkJobAsync(browser, request);
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK), await started.Content.ReadAsStringAsync());
        var jobId = (await started.Content.ReadFromJsonAsync<JobEndpoints.Started>())!.JobId;

        var assignment = await assigned.Task.WaitAsync(Wait);
        using var agentHttp = site.Agent(token);
        using var audio = await agentHttp.GetAsync(Protocol.Routes.JobAudio(jobId));
        Assert.Multiple(() =>
        {
            Assert.That(assignment.Request.SongUrl, Is.EqualTo(Link));
            Assert.That(assignment.AudioExtension, Is.EqualTo(".mp3"), "the PC makes the song an .mp3");
            Assert.That(audio.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "no song went to the site");
        });

        await agent.InvokeAsync(Protocol.FromAgent.Progress, new JobProgress(jobId, JobStage.Downloading, Artist: "Rick Astley", Title: "Never Gonna Give You Up"));
        Assert.That((await named.Task.WaitAsync(Wait)).Artist, Is.EqualTo("Rick Astley"), "the page hears the names");
        var view = (await browser.GetFromJsonAsync<List<JobView>>(Protocol.Routes.Jobs, TestSite.Json))!.Single();

        using (var uploaded = await agentHttp.PutAsync(Protocol.Routes.JobUpload(jobId), new ByteArrayContent([9, 8, 7])))
            uploaded.EnsureSuccessStatusCode();
        await agent.InvokeAsync(Protocol.FromAgent.Finish, new JobResult(jobId, [new DifficultyResult("Oni", 4.8, 4.9, 500, false)], 1.5));
        using var download = await browser.GetAsync($"/api/jobs/{jobId}/result");

        Assert.Multiple(() =>
        {
            Assert.That(view.Request.Artist, Is.EqualTo("Rick Astley"), "a reloaded page shows them too");
            Assert.That(view.Request.Title, Is.EqualTo("Never Gonna Give You Up"));
            Assert.That(download.Content.Headers.ContentDisposition?.FileName?.Trim('"'), Is.EqualTo("Rick Astley - Never Gonna Give You Up.osz"));
        });
    }

    [Test]
    public async Task Links_are_youtube_ones_alone_and_need_an_agent_that_fetches_them()
    {
        using var site = new TestSite();
        var workspace = TestSite.NewWorkspace();
        using var browser = site.Browser(workspace);
        var token = await site.PairAsync(browser);
        await using var agent = site.AgentHub(token);
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);
        var request = TestSite.Request with { SongUrl = Link };

        using var olderAgent = await PostLinkJobAsync(browser, request);
        await agent.InvokeAsync(Protocol.FromAgent.Hello, LinkInfo, (string?)null);
        using var elsewhere = await PostLinkJobAsync(browser, request with { SongUrl = "https://example.com/song.mp3" });
        using var notALink = await PostLinkJobAsync(browser, request with { SongUrl = "youtube" });
        using var both = await PostLinkJobAsync(browser, request, song: [1, 2, 3]);

        Assert.Multiple(async () =>
        {
            Assert.That(olderAgent.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await olderAgent.Content.ReadAsStringAsync(), Does.Contain("older agent"));
            Assert.That(elsewhere.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await elsewhere.Content.ReadAsStringAsync(), Does.Contain("Only YouTube links"));
            Assert.That(notALink.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(both.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "a song or a link, not both");
        });
    }

    [Test]
    public void Without_a_link_the_song_still_needs_its_names()
    {
        Assert.Multiple(() =>
        {
            Assert.That(JobLimits.Problem(TestSite.Request with { Title = "" }), Is.EqualTo("The song needs a title."));
            Assert.That(JobLimits.Problem(TestSite.Request with { Title = "", Artist = "", SongUrl = Link }), Is.Null);
            Assert.That(JobLimits.Problem(TestSite.Request with { SongUrl = "https://youtu.be/dQw4w9WgXcQ" }), Is.Null);
            Assert.That(JobLimits.Problem(TestSite.Request with { SongUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ" }), Is.Null);
        });
    }

    private static async Task<HttpResponseMessage> PostLinkJobAsync(HttpClient browser, JobRequest request, byte[]? song = null)
    {
        using var form = new MultipartFormDataContent();
        if (song is not null)
            form.Add(new ByteArrayContent(song), "audio", "Band - Song.mp3");
        form.Add(new StringContent(JsonSerializer.Serialize(request, TestSite.Json)), "request");
        return await browser.PostAsync(Protocol.Routes.Jobs, form);
    }
}
