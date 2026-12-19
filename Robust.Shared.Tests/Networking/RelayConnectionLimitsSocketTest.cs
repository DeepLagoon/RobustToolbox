using System.Diagnostics;
using System.Net;
using Lidgren.Network;
using NUnit.Framework;

namespace Robust.Shared.Tests.Networking;

[TestFixture]
public sealed class RelayConnectionLimitsSocketTest
{
    private readonly List<NetPeer> _peers = new();

    [TearDown]
    public void Shutdown()
    {
        foreach (var peer in _peers)
            peer.Shutdown("test complete");
        foreach (var peer in _peers)
            Assert.That(() => peer.Status, Is.EqualTo(NetPeerStatus.NotRunning).After(5000).PollEvery(10));
        _peers.Clear();
    }

    private NetServer StartServer(bool requireApproval = false)
    {
        var config = new NetPeerConfiguration("relay-socket-test")
        {
            LocalAddress = IPAddress.Loopback,
            MaximumConnections = 3,
            MaximumIpConnections = 1,
            MaximumRapidConnections = 20
        };
        config.SetMessageTypeEnabled(NetIncomingMessageType.ConnectionApproval, requireApproval);
        var server = new NetServer(config);
        _peers.Add(server);
        server.Start();
        return server;
    }

    private NetClient Connect(NetServer server)
    {
        // Keep the normal handshake lifetime. The first client must remain pending
        // while the other peers start and the server rejects the excess request.
        var client = new NetClient(new NetPeerConfiguration("relay-socket-test")
        {
            LocalAddress = IPAddress.Loopback
        });
        _peers.Add(client);
        client.Start();
        client.Connect(new IPEndPoint(IPAddress.Loopback, server.Port));
        return client;
    }

    private static NetIncomingMessage Receive(NetPeer peer, NetIncomingMessageType type)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (peer.WaitMessage(25) is not { } msg)
                continue;
            if (msg.MessageType == type)
                return msg;
            peer.Recycle(msg);
        }
        throw new AssertionException($"No {type} message received.");
    }

    private static string ExpectStatus(NetClient client, NetConnectionStatus status)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(5))
        {
            var message = Receive(client, NetIncomingMessageType.StatusChanged);
            var actual = (NetConnectionStatus)message.ReadByte();
            var reason = message.ReadString();
            client.Recycle(message);
            if (actual is not (NetConnectionStatus.Connected or NetConnectionStatus.Disconnected))
                continue;
            Assert.That(actual, Is.EqualTo(status), reason);
            return reason;
        }
        throw new AssertionException($"No terminal connection status {status}.");
    }

    [Test]
    public void RunningServerUsesUpdatedRelayPolicyAndRetainsTotalCap()
    {
        var server = StartServer();
        ExpectStatus(Connect(server), NetConnectionStatus.Connected);
        Assert.That(ExpectStatus(Connect(server), NetConnectionStatus.Disconnected),
            Is.EqualTo("Too many connections from your network"));

        // Publish while the first client is still connected, without restarting the socket.
        server.Configuration.RelayConnectionLimits = new NetRelayConnectionLimits([IPAddress.Loopback], 3);
        ExpectStatus(Connect(server), NetConnectionStatus.Connected);
        ExpectStatus(Connect(server), NetConnectionStatus.Connected);
        Assert.That(ExpectStatus(Connect(server), NetConnectionStatus.Disconnected), Is.EqualTo("Server full"));
        Assert.That(server.ConnectionsCount, Is.EqualTo(3));
    }

    [Test]
    public void RelayStillRequiresConnectionApproval()
    {
        var server = StartServer(requireApproval: true);
        server.Configuration.RelayConnectionLimits = new NetRelayConnectionLimits([IPAddress.Loopback]);
        var client = Connect(server);
        var approval = Receive(server, NetIncomingMessageType.ConnectionApproval);
        Assert.That(client.ConnectionStatus, Is.Not.EqualTo(NetConnectionStatus.Connected));
        approval.SenderConnection!.Deny("approval denied in test");
        server.Recycle(approval);
        Assert.That(ExpectStatus(client, NetConnectionStatus.Disconnected), Is.EqualTo("approval denied in test"));
    }

    [Test]
    public void PendingApprovalsDoNotConsumeActiveSlotsAndCanFinishAtCapacity()
    {
        var server = StartServer(requireApproval: true);
        server.Configuration.RelayConnectionLimits = new NetRelayConnectionLimits([IPAddress.Loopback]);
        server.Configuration.MaximumPendingApprovals = 4;
        var clients = new List<NetClient>();
        var requests = new List<NetIncomingMessage>();
        for (var i = 0; i < 4; i++)
        {
            clients.Add(Connect(server));
            requests.Add(Receive(server, NetIncomingMessageType.ConnectionApproval));
        }
        Assert.That(server.ConnectionsCount, Is.Zero);
        Assert.That(ExpectStatus(Connect(server), NetConnectionStatus.Disconnected), Is.EqualTo("Server busy"));
        for (var i = 0; i < 3; i++)
        {
            requests[i].SenderConnection!.Approve();
            server.Recycle(requests[i]);
            ExpectStatus(clients[i], NetConnectionStatus.Connected);
        }
        requests[3].SenderConnection!.Approve();
        server.Recycle(requests[3]);
        Assert.That(ExpectStatus(clients[3], NetConnectionStatus.Disconnected), Is.EqualTo("Server full"));
        Assert.That(server.ConnectionsCount, Is.EqualTo(3));
    }

    [Test]
    public void RemovingRelayRestoresOrdinaryCapWithoutKickingExistingClients()
    {
        var server = StartServer();
        server.Configuration.RelayConnectionLimits = new NetRelayConnectionLimits([IPAddress.Loopback]);
        var first = Connect(server);
        var second = Connect(server);
        ExpectStatus(first, NetConnectionStatus.Connected);
        ExpectStatus(second, NetConnectionStatus.Connected);
        server.Configuration.RelayConnectionLimits = NetRelayConnectionLimits.Empty;
        Assert.That(ExpectStatus(Connect(server), NetConnectionStatus.Disconnected),
            Is.EqualTo("Too many connections from your network"));
        Assert.That(first.ConnectionStatus, Is.EqualTo(NetConnectionStatus.Connected));
        Assert.That(second.ConnectionStatus, Is.EqualTo(NetConnectionStatus.Connected));
        Assert.That(server.ConnectionsCount, Is.EqualTo(2));
    }
}
