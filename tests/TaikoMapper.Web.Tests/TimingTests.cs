using System.Net;
using Microsoft.AspNetCore.SignalR.Client;
using NUnit.Framework;
using TaikoMapper.Remote;

namespace TaikoMapper.Web.Tests;

public class TimingTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>An agent from before timing set by hand: it can analyse, and nothing more.</summary>
    private static readonly AgentInfo AnalysisOnly = TestSite.Info with { Features = [Protocol.Features.Analysis] };

    [Test]
    public async Task Timing_set_by_hand_reaches_an_agent_that_can_use_it()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        var assign = new TaskCompletionSource<JobAssignment>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        agent.On<JobAssignment>(Protocol.ToAgent.Assign, a => assign.TrySetResult(a));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.Info, (string?)null);

        using var started = await TestSite.PostJobAsync(browser, [1], TestSite.Request with { Bpm = 180, OffsetMs = 1234 });
        var assignment = await assign.Task.WaitAsync(Wait);

        Assert.Multiple(async () =>
        {
            Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK), await started.Content.ReadAsStringAsync());
            Assert.That(assignment.Request.Bpm, Is.EqualTo(180));
            Assert.That(assignment.Request.OffsetMs, Is.EqualTo(1234));
        });
    }

    [TestCase(180.0, null)]
    [TestCase(null, 1234.0)]
    public async Task Timing_set_by_hand_is_refused_for_an_agent_that_would_ignore_it(double? bpm, double? offsetMs)
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, AnalysisOnly, (string?)null);

        using var refused = await TestSite.PostJobAsync(browser, [1], TestSite.Request with { Bpm = bpm, OffsetMs = offsetMs });
        using var plain = await TestSite.PostJobAsync(browser, [1], TestSite.Request);

        Assert.Multiple(async () =>
        {
            Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("older agent"));
            Assert.That(plain.StatusCode, Is.EqualTo(HttpStatusCode.OK), "without timing it still works");
        });
    }

    [Test]
    public async Task An_old_agent_still_takes_a_job_without_timing()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        await using var agent = site.AgentHub(await site.PairAsync(browser));
        await agent.StartAsync();
        await agent.InvokeAsync(Protocol.FromAgent.Hello, TestSite.OldInfo, (string?)null);

        using var started = await TestSite.PostJobAsync(browser, [1], TestSite.Request);

        Assert.That(started.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [TestCase(5.0, null)]
    [TestCase(null, 1e12)]
    public async Task Bad_timing_is_rejected(double? bpm, double? offsetMs)
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());

        using var response = await TestSite.PostJobAsync(browser, [1], TestSite.Request with { Bpm = bpm, OffsetMs = offsetMs });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }
}
