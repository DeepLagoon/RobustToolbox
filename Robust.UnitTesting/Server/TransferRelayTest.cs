using System;
using System.Net;
using NUnit.Framework;
using Robust.Server.Network.Transfer;

namespace Robust.UnitTesting.Server;

[TestFixture]
public sealed class TransferRelayTest
{
    private const string Endpoint = "https://game.example.org/transfer/";
    private const string Relay = "192.0.2.10";

    [TestCase(Relay, Relay, Relay)]
    [TestCase("::ffff:192.0.2.10", Relay, Relay)]
    [TestCase("192.0.2.100", Relay, "game.example.org")]
    [TestCase("2001:db8::1", Relay, "game.example.org")]
    [TestCase(Relay, "", "game.example.org")]
    [TestCase(Relay, "192.0.2.0/24", "game.example.org")]
    [TestCase(Relay, "relay.example.org", "game.example.org")]
    public void OnlyExactRelayPeerUsesMirror(string peer, string configured, string expectedHost)
    {
        var url = ServerTransferImplWebSocket.GetTransferUrl(Endpoint, configured, IPAddress.Parse(peer));
        Assert.That(new Uri(url), Is.EqualTo(new Uri($"wss://{expectedHost}/transfer/rt_transfer_init")));
    }

    [Test]
    public void PreservesHttpsPortAndPath()
    {
        var url = ServerTransferImplWebSocket.GetTransferUrl(
            "https://game.example.org:9443/a/b", Relay, IPAddress.Parse(Relay));
        Assert.That(url, Is.EqualTo("wss://192.0.2.10:9443/a/b/rt_transfer_init"));
    }

    [Test]
    public void NeverRoutesCleartextTransferToRelay()
    {
        var url = ServerTransferImplWebSocket.GetTransferUrl(
            "http://localhost:1212/", Relay, IPAddress.Parse(Relay));
        Assert.That(url, Is.EqualTo("ws://localhost:1212/rt_transfer_init"));
    }
}
