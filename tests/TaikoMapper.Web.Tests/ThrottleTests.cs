using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using TaikoMapper.Web.Access;

namespace TaikoMapper.Web.Tests;

public class ThrottleTests
{
    private const string Header = "X-Client-Address";

    [Test]
    public void With_a_client_address_header_failures_count_per_visitor()
    {
        var throttle = new LoginThrottle(TimeProvider.System, Settings(Header));
        var guesser = Request("203.0.113.7");

        for (var i = 0; i < 5; i++)
            throttle.Failed(guesser);

        Assert.Multiple(() =>
        {
            Assert.That(throttle.ClientOf(guesser), Is.EqualTo("203.0.113.7"));
            Assert.That(throttle.Blocked(guesser), Is.Not.Null);
            Assert.That(throttle.Blocked(Request("203.0.113.8")), Is.Null, "another visitor behind the same proxy");
            Assert.That(throttle.ClientOf(Request(null)), Is.EqualTo("127.0.0.1"), "no header: the connection");
        });
    }

    [Test]
    public void Without_the_setting_the_header_is_ignored()
    {
        var throttle = new PairingThrottle(TimeProvider.System, Settings(null));

        for (var i = 0; i < 10; i++)
            throttle.Failed(Request($"203.0.113.{i}"));

        Assert.Multiple(() =>
        {
            Assert.That(throttle.ClientOf(Request("203.0.113.7")), Is.EqualTo("127.0.0.1"));
            Assert.That(throttle.Blocked(Request("198.51.100.1")), Is.Not.Null, "a forged header isn't a new client");
        });
    }

    private static IConfiguration Settings(string? header) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [FailureThrottle.ClientAddressHeaderSetting] = header })
            .Build();

    /// <summary>A request arriving from a proxy on this machine, reporting the visitor's address (if given).</summary>
    private static DefaultHttpContext Request(string? clientAddress)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        if (clientAddress is not null)
            context.Request.Headers[Header] = clientAddress;
        return context;
    }
}
