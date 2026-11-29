using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using NUnit.Framework;
using TaikoMapper.Remote;

namespace TaikoMapper.Web.Tests;

public partial class AccessTests
{
    private const string Password = "correct horse battery";

    [Test]
    public async Task Without_signing_in_the_api_refuses_and_pages_go_to_sign_in()
    {
        using var site = new TestSite(Password);
        using var browser = site.Browser(TestSite.NewWorkspace());

        using var api = await browser.GetAsync(Protocol.Routes.Jobs);
        using var page = await browser.GetAsync("/");

        Assert.Multiple(() =>
        {
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(page.Headers.Location?.ToString(), Does.Contain("/login"));
        });
    }

    [Test]
    public async Task Without_a_password_the_site_is_open_on_the_server_too()
    {
        using var site = new TestSite(password: null, environment: "Production");
        using var browser = site.Browser(TestSite.NewWorkspace());

        using var api = await browser.GetAsync(Protocol.Routes.Jobs);
        using var page = await browser.GetAsync("/");
        using var login = await browser.GetAsync("/login");

        Assert.Multiple(() =>
        {
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(login.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), "nothing to sign in to");
        });
    }

    [Test]
    public async Task The_password_opens_the_site()
    {
        using var site = new TestSite(Password);
        using var client = site.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var signIn = await SignInAsync(client, Password);
        using var api = await client.GetAsync(Protocol.Routes.Jobs);

        Assert.Multiple(() =>
        {
            Assert.That(signIn.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    [Test]
    public async Task A_wrong_password_is_refused()
    {
        using var site = new TestSite(Password);
        using var client = site.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        using var signIn = await SignInAsync(client, "wrong password!");
        using var api = await client.GetAsync(Protocol.Routes.Jobs);

        Assert.Multiple(async () =>
        {
            Assert.That(await signIn.Content.ReadAsStringAsync(), Does.Contain("Wrong password"));
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        });
    }

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string password)
    {
        var form = await client.GetStringAsync("/login");
        var token = AntiforgeryToken().Match(form).Groups[1].Value;
        return await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Password"] = password,
            ["__RequestVerificationToken"] = token,
        }));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryToken();
}
