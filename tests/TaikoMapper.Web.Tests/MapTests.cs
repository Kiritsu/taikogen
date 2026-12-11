using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.SignalR.Client;
using NUnit.Framework;
using TaikoMapper.Remote;
using TaikoMapper.Web.Jobs;

namespace TaikoMapper.Web.Tests;

/// <summary>Beatmaps sent with a song to analyse, for the analysis page to compare with.</summary>
public class MapTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>An agent from before beatmaps could be sent along: it analyses songs, and nothing more.</summary>
    private static readonly AgentInfo NoMaps = TestSite.Info with { Features = [Protocol.Features.Analysis, Protocol.Features.Timing] };

    private static (string, byte[]) Osu(string name, string text = "osu file format v14") => (name, Encoding.UTF8.GetBytes(text));

    [Test]
    public async Task The_maps_reach_the_pc_with_the_song()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        var token = await site.PairAsync(browser);
        var analyze = new TaskCompletionSource<AnalysisAssignment>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var agent = site.AgentHub(token);
        agent.On<AnalysisAssignment>(Protocol.ToAgent.Analyze, a => analyze.TrySetResult(a));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);

        using var started = await TestSite.PostAnalysisAsync(browser, [1, 2, 3], null, maps: [Osu("Band - Song (someone) [Oni].osu", "first"), Osu("b.OSU", "second")]);
        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK), await started.Content.ReadAsStringAsync());
        var jobId = (await started.Content.ReadFromJsonAsync<JobEndpoints.Started>())!.JobId;
        var assignment = await analyze.Task.WaitAsync(Wait);

        using var agentHttp = site.Agent(token);
        using var stranger = site.Agent(await site.PairAsync(site.Browser(TestSite.NewWorkspace())));
        using var beyond = await agentHttp.GetAsync(Protocol.Routes.JobMap(jobId, 2));
        using var stolen = await stranger.GetAsync(Protocol.Routes.JobMap(jobId, 0));
        Assert.Multiple(async () =>
        {
            Assert.That(assignment.Maps, Is.EqualTo(2));
            Assert.That(await agentHttp.GetStringAsync(Protocol.Routes.JobMap(jobId, 0)), Is.EqualTo("first"));
            Assert.That(await agentHttp.GetStringAsync(Protocol.Routes.JobMap(jobId, 1)), Is.EqualTo("second"));
            Assert.That(beyond.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(stolen.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "another workspace's PC can't");
        });
    }

    [Test]
    public async Task Without_maps_the_pc_is_told_of_none()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        var analyze = new TaskCompletionSource<AnalysisAssignment>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        agent.On<AnalysisAssignment>(Protocol.ToAgent.Analyze, a => analyze.TrySetResult(a));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, NoMaps, (string?)null);

        using var started = await TestSite.PostAnalysisAsync(browser, [1, 2, 3], null);

        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await analyze.Task.WaitAsync(Wait)).Maps, Is.Zero);
    }

    [Test]
    public async Task Maps_are_refused_for_an_agent_that_cant_read_them()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, NoMaps, (string?)null);

        using var refused = await TestSite.PostAnalysisAsync(browser, [1, 2, 3], null, maps: [Osu("a.osu")]);

        Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("too old to read beatmaps"));
    }

    [Test]
    public async Task Bad_maps_are_rejected()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);

        using var notOsu = await TestSite.PostAnalysisAsync(browser, [1], null, maps: [Osu("a.osz")]);
        using var empty = await TestSite.PostAnalysisAsync(browser, [1], null, maps: [("a.osu", [])]);
        using var tooMany = await TestSite.PostAnalysisAsync(browser, [1], null, maps: [.. Enumerable.Range(0, JobLimits.MaxMaps + 1).Select(i => Osu($"{i}.osu"))]);
        using var tooBig = await TestSite.PostAnalysisAsync(browser, [1], null, maps: [("a.osu", new byte[JobLimits.MaxMapBytes + 1])]);

        Assert.Multiple(() =>
        {
            Assert.That(notOsu.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(tooMany.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(tooBig.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        });
    }
}
