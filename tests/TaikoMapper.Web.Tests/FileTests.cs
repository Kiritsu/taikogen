using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using TaikoMapper.Remote;

namespace TaikoMapper.Web.Tests;

public class FileTests
{
    [Test]
    public async Task Agents_get_the_sites_model_and_its_version()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        using var agent = site.Agent(await site.PairAsync(browser));
        using var before = await agent.GetAsync(Protocol.Routes.Model);

        var folder = Directory.CreateDirectory(Path.Combine(site.DataPath, "model")).FullName;
        byte[] weights = [1, 2, 3];
        File.WriteAllBytes(Path.Combine(folder, "model.dat"), weights);
        File.WriteAllText(Path.Combine(folder, "model.dat.json"), "{}");

        var info = await agent.GetFromJsonAsync<ModelInfo>(Protocol.Routes.Model);
        var downloaded = await agent.GetByteArrayAsync(Protocol.Routes.ModelFile("model.dat"));
        using var other = await agent.GetAsync(Protocol.Routes.ModelFile("agents.json"));
        using var stranger = await site.CreateClient().GetAsync(Protocol.Routes.Model);

        Assert.Multiple(() =>
        {
            Assert.That(before.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "no model on the site yet");
            Assert.That(info!.Version, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData([.. weights, .. Encoding.UTF8.GetBytes("{}")]))));
            Assert.That(info.Files, Is.EqualTo(new[] { "model.dat", "model.dat.json" }));
            Assert.That(info.Bytes, Is.EqualTo(5));
            Assert.That(downloaded, Is.EqualTo(weights));
            Assert.That(other.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "only the model's files are served");
            Assert.That(stranger.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "only to paired PCs");
        });
    }

    [Test]
    public async Task Pages_download_the_agent_when_the_site_hosts_it()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        var before = await browser.GetFromJsonAsync<Downloads>("/api/downloads");

        var folder = Directory.CreateDirectory(Path.Combine(site.DataPath, "downloads")).FullName;
        byte[] program = [7, 7, 7, 7];
        File.WriteAllBytes(Path.Combine(folder, "taikomapper-agent.exe"), program);

        var after = await browser.GetFromJsonAsync<Downloads>("/api/downloads");
        using var download = await browser.GetAsync(Protocol.Routes.AgentDownload);

        Assert.Multiple(async () =>
        {
            Assert.That(before!.Agent, Is.Null);
            Assert.That(after!.Agent!.Bytes, Is.EqualTo(4));
            Assert.That(await download.Content.ReadAsByteArrayAsync(), Is.EqualTo(program));
            Assert.That(download.Content.Headers.ContentDisposition?.FileName?.Trim('"'), Is.EqualTo("taikomapper-agent.exe"));
        });
    }

    [Test]
    public async Task Agents_get_the_agent_the_site_hands_out_to_update_themselves()
    {
        using var site = new TestSite();
        using var browser = site.Browser(TestSite.NewWorkspace());
        using var agent = site.Agent(await site.PairAsync(browser));
        using var before = await agent.GetAsync(Protocol.Routes.Release);

        var folder = Directory.CreateDirectory(Path.Combine(site.DataPath, "downloads")).FullName;
        byte[] program = [7, 7, 7, 7];
        File.WriteAllBytes(Path.Combine(folder, "taikomapper-agent.exe"), program);
        var release = await agent.GetFromJsonAsync<AgentRelease>(Protocol.Routes.Release);
        var file = await agent.GetByteArrayAsync(Protocol.Routes.ReleaseFile);

        byte[] newer = [8, 8, 8, 8, 8];
        File.WriteAllBytes(Path.Combine(folder, "taikomapper-agent.exe"), newer);
        File.SetLastWriteTimeUtc(Path.Combine(folder, "taikomapper-agent.exe"), DateTime.UtcNow.AddMinutes(1));
        var next = await agent.GetFromJsonAsync<AgentRelease>(Protocol.Routes.Release);
        using var stranger = await site.CreateClient().GetAsync(Protocol.Routes.Release);
        using var strangerFile = await site.CreateClient().GetAsync(Protocol.Routes.ReleaseFile);

        Assert.Multiple(() =>
        {
            Assert.That(before.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the site hands out no agent yet");
            Assert.That(release, Is.EqualTo(new AgentRelease(Convert.ToHexStringLower(SHA256.HashData(program)), 4)));
            Assert.That(file, Is.EqualTo(program));
            Assert.That(next, Is.EqualTo(new AgentRelease(Convert.ToHexStringLower(SHA256.HashData(newer)), 5)), "a new agent on the site");
            Assert.That(stranger.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "only to paired PCs");
            Assert.That(strangerFile.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        });
    }
}
