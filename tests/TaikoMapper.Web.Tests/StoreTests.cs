using System.Reflection;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using TaikoMapper.Remote;
using TaikoMapper.Web.Agents;
using TaikoMapper.Web.Jobs;

namespace TaikoMapper.Web.Tests;

public class StoreTests
{
    private string _data = null!;
    private ManualTime _time = null!;

    [SetUp]
    public void SetUp()
    {
        _data = Path.Combine(Path.GetTempPath(), $"taiko-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_data);
        _time = new ManualTime(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_data, recursive: true);

    private JobStore Jobs() => new(Options.Create(new StorageOptions { DataPath = _data, KeepJobsMinutes = 60 }), _time);

    [Test]
    public async Task Jobs_and_their_files_are_deleted_after_the_keep_time()
    {
        var jobs = Jobs();
        var job = await jobs.CreateAsync("w", TestSite.Request, new MemoryStream([1, 2]), ".mp3", CancellationToken.None);

        _time.Now += TimeSpan.FromMinutes(59);
        var early = jobs.Expire();
        _time.Now += TimeSpan.FromMinutes(2);
        var late = jobs.Expire();

        Assert.Multiple(() =>
        {
            Assert.That(early, Is.Zero);
            Assert.That(late, Is.EqualTo(1));
            Assert.That(jobs.Get(job.Id), Is.Null);
            Assert.That(Directory.Exists(job.Folder), Is.False);
        });
    }

    [Test]
    public async Task A_job_that_went_silent_no_longer_blocks_the_next()
    {
        var jobs = Jobs();
        var job = await jobs.CreateAsync("w", TestSite.Request, new MemoryStream([1]), ".mp3", CancellationToken.None);

        var busy = jobs.ActiveFor("w");
        _time.Now += JobStore.StaleAfter + TimeSpan.FromSeconds(1);
        var afterSilence = jobs.ActiveFor("w");

        Assert.Multiple(() =>
        {
            Assert.That(busy, Is.SameAs(job));
            Assert.That(afterSilence, Is.Null);
            Assert.That(job.Stage, Is.EqualTo(JobStage.Failed));
        });
    }

    [Test]
    public void Pairing_codes_expire_and_ignore_case_and_dashes()
    {
        var codes = new PairingCodes(_time);
        var (fresh, _) = codes.Create("w1");
        var (stale, _) = codes.Create("w2");

        var redeemed = codes.Redeem(fresh.ToLowerInvariant().Replace("-", " "));
        _time.Now += PairingCodes.Lifetime + TimeSpan.FromSeconds(1);

        Assert.Multiple(() =>
        {
            Assert.That(fresh, Does.Match("^[A-Z2-9]{4}-[A-Z2-9]{4}$"));
            Assert.That(redeemed, Is.EqualTo("w1"));
            Assert.That(codes.Redeem(stale), Is.Null, "expired");
        });
    }

    [Test]
    public void Pairings_survive_a_restart_and_only_the_token_hash_is_stored()
    {
        var options = Options.Create(new StorageOptions { DataPath = _data });
        var (agent, token) = new AgentRegistry(options, _time).Pair("w", "desk");

        var reloaded = new AgentRegistry(options, _time);

        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Authenticate(token)?.Id, Is.EqualTo(agent.Id));
            Assert.That(reloaded.Authenticate(token + "x"), Is.Null);
            Assert.That(File.ReadAllText(Path.Combine(_data, "agents.json")), Does.Not.Contain(token));
        });
    }

    [Test]
    public void The_agent_hub_answers_to_the_protocol_names()
    {
        var methods = typeof(AgentHub).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Select(m => m.Name);

        Assert.That(methods, Is.SupersetOf(new[] { Protocol.FromAgent.Hello, Protocol.FromAgent.Progress, Protocol.FromAgent.Finish, Protocol.FromAgent.Fail }));
    }

    [TestCase(0.2, "Star ratings")]
    [TestCase(16.0, "Star ratings")]
    public void Requests_are_checked(double stars, string problem) =>
        Assert.That(JobLimits.Problem(TestSite.Request with { Difficulties = [new DifficultySpec(null, stars)] }), Does.StartWith(problem));

    [TestCase(-1.5, "Bursts")]
    [TestCase(1.5, "Bursts")]
    [TestCase(double.NaN, "Bursts")]
    [TestCase(-1.0, null)]
    [TestCase(0.6, null)]
    public void The_bursts_setting_is_checked_in_a_request(double bursts, string? problem)
    {
        var found = JobLimits.Problem(TestSite.Request with { Bursts = bursts });

        if (problem is null)
            Assert.That(found, Is.Null);
        else
            Assert.That(found, Does.StartWith(problem));
    }

    [TestCase(5.0, null, "The BPM")]
    [TestCase(1001.0, null, "The BPM")]
    [TestCase(null, 1e12, "The offset")]
    [TestCase(180.0, 1234.0, null)]
    public void Timing_set_by_hand_is_checked_in_a_request(double? bpm, double? offsetMs, string? problem)
    {
        var found = JobLimits.Problem(TestSite.Request with { Bpm = bpm, OffsetMs = offsetMs });

        if (problem is null)
            Assert.That(found, Is.Null);
        else
            Assert.That(found, Does.StartWith(problem));
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
