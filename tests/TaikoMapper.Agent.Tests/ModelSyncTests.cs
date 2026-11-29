using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using NUnit.Framework;
using TaikoMapper.Remote;

namespace TaikoMapper.Agent.Tests;

public class ModelSyncTests
{
    private string _cache = null!;
    private FakeSite _site = null!;
    private HttpClient _http = null!;
    private readonly List<string> _log = [];

    [SetUp]
    public void SetUp()
    {
        _cache = Path.Combine(Path.GetTempPath(), $"taiko-models-{Guid.NewGuid():N}");
        _site = new FakeSite();
        _http = new HttpClient(_site) { BaseAddress = new Uri("http://site.test") };
    }

    [TearDown]
    public void TearDown()
    {
        _http.Dispose();
        _site.Dispose();
        if (Directory.Exists(_cache))
            Directory.Delete(_cache, recursive: true);
    }

    private Task<(string WeightsPath, string Version)> SyncAsync() =>
        new ModelSync(_http, _cache).EnsureAsync(_log.Add, CancellationToken.None);

    [Test]
    public async Task Downloads_the_model_once_then_uses_the_copy()
    {
        _site.Publish([1, 2, 3], [4, 5]);

        var (first, version) = await SyncAsync();
        var downloadsAfterFirst = _site.FileRequests;
        var (second, _) = await SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(first), Is.EqualTo(new byte[] { 1, 2, 3 }));
            Assert.That(File.ReadAllBytes(first + ".json"), Is.EqualTo(new byte[] { 4, 5 }), "the config sits next to the weights");
            Assert.That(version, Is.EqualTo(_site.Version));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(downloadsAfterFirst, Is.EqualTo(2));
            Assert.That(_site.FileRequests, Is.EqualTo(2), "nothing downloaded the second time");
        });
    }

    [Test]
    public async Task A_retrained_model_replaces_the_old_copy()
    {
        _site.Publish([1], [2]);
        var (old, _) = await SyncAsync();

        _site.Publish([9, 9], [8]);
        var (updated, _) = await SyncAsync();

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllBytes(updated), Is.EqualTo(new byte[] { 9, 9 }));
            Assert.That(File.Exists(old), Is.False, "the old copy is gone");
        });
    }

    [Test]
    public void A_download_that_does_not_match_the_version_is_refused()
    {
        _site.Publish([1, 2, 3], [4]);
        _site.Corrupt = true;

        Assert.ThrowsAsync<InvalidDataException>(SyncAsync);
        Assert.That(Directory.GetDirectories(_cache), Is.Empty, "nothing is kept");
    }

    [Test]
    public void A_site_without_a_model_says_so() =>
        Assert.ThrowsAsync<InvalidOperationException>(SyncAsync);

    /// <summary>Serves a model like the website: its description and its two files.</summary>
    private sealed class FakeSite : HttpMessageHandler
    {
        private byte[]? _weights;
        private byte[]? _config;

        public string Version { get; private set; } = "";
        public int FileRequests { get; private set; }
        public bool Corrupt { get; set; }

        public void Publish(byte[] weights, byte[] config)
        {
            (_weights, _config) = (weights, config);
            Version = Convert.ToHexStringLower(SHA256.HashData([.. weights, .. config]));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (_weights is null || _config is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            if (path == Protocol.Routes.Model)
            {
                var info = new ModelInfo(Version, ["model.dat", "model.dat.json"], _weights.Length + _config.Length);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(info) });
            }

            FileRequests++;
            var bytes = path == Protocol.Routes.ModelFile("model.dat") ? _weights : _config;
            if (Corrupt)
                bytes = [.. bytes, 0];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
        }
    }
}
