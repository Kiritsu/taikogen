using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using NUnit.Framework;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent.Tests;

public class AgentUpdateTests
{
    private string _folder = null!;
    private string _exe = null!;
    private FakeSite _site = null!;
    private HttpClient _http = null!;
    private readonly List<string> _log = [];

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"taiko-update-{Guid.NewGuid():N}")).FullName;
        _exe = Path.Combine(_folder, "taikomapper-agent.exe");
        File.WriteAllBytes(_exe, [1, 1, 1]);
        _site = new FakeSite();
        _http = new HttpClient(_site) { BaseAddress = new Uri("http://site.test") };
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _site.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Test]
    public async Task Nothing_is_downloaded_when_the_site_hands_out_this_agent_or_none()
    {
        var update = new AgentUpdate(_http, _exe);
        var none = await update.DownloadAsync(_log.Add, CancellationToken.None);
        _site.Publish([1, 1, 1]);
        var same = await update.DownloadAsync(_log.Add, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(none, Is.Null, "the site hands out no agent");
            Assert.That(same, Is.Null, "the site's agent is this one");
            Assert.That(_site.FileRequests, Is.Zero);
            Assert.That(File.Exists(_exe + ".new"), Is.False);
        });
    }

    [Test]
    public async Task Another_agent_is_downloaded_next_to_this_one_then_copied_over_it_once_it_ends()
    {
        byte[] newer = [2, 2, 2, 2];
        _site.Publish(newer);
        var update = new AgentUpdate(_http, _exe);

        var staged = await update.DownloadAsync(_log.Add, CancellationToken.None);
        var stagedBytes = File.ReadAllBytes(staged!);
        // The handover's second half, as the downloaded agent runs it: the old one has ended (no such process).
        AgentUpdate.Replace(staged!, _exe, oldProcessId: int.MaxValue, TimeSpan.FromSeconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(staged, Is.EqualTo(_exe + ".new"));
            Assert.That(stagedBytes, Is.EqualTo(newer));
            Assert.That(File.ReadAllBytes(_exe), Is.EqualTo(newer));
            Assert.That(_log, Has.Some.Contains("downloading"));
        });

        AgentUpdate.CleanUp(_exe);
        Assert.That(Directory.GetFiles(_folder), Is.EqualTo(new[] { _exe }), "a later start removes the download");
    }

    [Test]
    public void The_old_agent_is_replaced_only_once_it_has_ended()
    {
        var staged = _exe + ".new";
        File.WriteAllBytes(staged, [2, 2]);

        // This process stands for an old agent that doesn't end.
        Assert.Throws<TimeoutException>(() => AgentUpdate.Replace(staged, _exe, Environment.ProcessId, TimeSpan.FromMilliseconds(50)));
        Assert.That(File.ReadAllBytes(_exe), Is.EqualTo(new byte[] { 1, 1, 1 }));
    }

    [Test]
    public void A_download_that_doesnt_match_the_sites_agent_is_refused()
    {
        _site.Publish([2, 2, 2, 2]);
        _site.Corrupt = true;
        var update = new AgentUpdate(_http, _exe);

        Assert.ThrowsAsync<InvalidDataException>(() => update.DownloadAsync(_log.Add, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(_exe + ".new"), Is.False);
            Assert.That(File.ReadAllBytes(_exe), Is.EqualTo(new byte[] { 1, 1, 1 }));
        });
    }

    [Test]
    public void The_new_agent_starts_with_the_same_options_but_the_used_pairing_code()
    {
        string[] args = ["--server", "https://site.test", "--pair", "ABC123", "--no-import"];

        Assert.Multiple(() =>
        {
            Assert.That(AgentUpdate.RestartArguments(args, ownWindow: false), Is.EqualTo(new[] { "--server", "https://site.test", "--no-import" }));
            Assert.That(AgentUpdate.RestartArguments([], ownWindow: true), Is.EqualTo(new[] { "--own-window" }));
            Assert.That(AgentUpdate.RestartArguments(["--own-window"], ownWindow: true), Is.EqualTo(new[] { "--own-window" }), "said once");
        });
    }

    [Test]
    public void Run_from_a_build_the_agent_never_updates_itself() =>
        Assert.That(AgentUpdate.PublishedPath, Is.Null);

    private sealed class FakeSite : HttpMessageHandler
    {
        private byte[]? _agent;

        public int FileRequests { get; private set; }
        public bool Corrupt { get; set; }

        public void Publish(byte[] agent) => _agent = agent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_agent is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var path = request.RequestUri!.AbsolutePath;
            if (path == Protocol.Routes.Release)
            {
                var release = new AgentRelease(Convert.ToHexStringLower(SHA256.HashData(_agent)), _agent.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(release) });
            }

            FileRequests++;
            byte[] bytes = Corrupt ? [.. _agent, 0] : _agent;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }
}
