using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;

namespace Robust.UnitTesting.Shared.Networking;

public sealed class StateSendAdmissionTest
{
    [Test]
    public void StateProducerDistinguishesWindowPressureFromActualAdmissionForEachConnection()
    {
        const NetDeliveryMethod delivery = NetDeliveryMethod.ReliableUnordered;
        var manager = new NetManager();
        typeof(NetManager).GetProperty(nameof(NetManager.IsServer))!.SetValue(manager, true);
        typeof(NetManager).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, true);
        typeof(NetManager).GetField("_loggerPacket", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, Mock.Of<ISawmill>());
        manager.StringTable.Strings.Add(1, nameof(MsgState));
        manager.StringTable.Strings.Add(2, nameof(MsgStateLeavePvs));

        var config = new NetPeerConfiguration("pvs-state-admission")
        {
            EnableSendBackpressure = true,
            SimulatedLoss = 1,
        };
        // Use the real Lidgren queues, with no socket or network thread.
        var peer = new NetPeer(config);
        typeof(NetPeer).GetField("m_networkThread", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(peer, Thread.CurrentThread);
        var (slow, slowChannel) = MakeChannel(1213);
        var (fast, fastChannel) = MakeChannel(1214);
        var window = new NetReliableSenderChannel(slow, NetUtility.GetWindowSize(delivery));
        slow.m_sendChannels[(int) delivery - 1] = window;
        for (var i = 0; i < window.WindowSize; i++)
            Assert.That(peer.SendMessage(peer.CreateMessage(), slow, delivery), Is.EqualTo(NetSendResult.Sent));
        window.SendQueuedMessages(1);

        var retries = new NetPendingSendQueue((_, _, _) => NetSocketSendResult.WouldBlock, n => new byte[n], n => n,
            _ => { }, (_, _) => { });
        retries.Send([1], 1, slow.RemoteEndPoint, 1, 1);
        typeof(NetPeer).GetField("_pendingSends", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(peer, retries);
        Assert.That(peer.SocketPendingBytes, Is.GreaterThan(0));
        Assert.That(NetManager.CheckStateSendCapacity(slowChannel, 0), Is.EqualTo(NetManager.StateSendBlock.ReliableSlots));
        Assert.That(NetManager.CheckStateSendCapacity(fastChannel, 0), Is.EqualTo(NetManager.StateSendBlock.None));

        using var stream = new MemoryStream();
        stream.Write([1, 2, 3]);
        var fastMessage = new MsgState { StateStream = stream, ForceSendReliably = true };
        var fastSend = manager.SendGameState(fastMessage, fastChannel, true);
        Assert.That(fastSend.Accepted, Is.True);
        var fastSender = fast.m_sendChannels[(int) delivery - 1]!;
        Assert.That(fastSender.QueuedSendsCount, Is.EqualTo(1));
        Assert.That(fastSend.EncryptedBytes, Is.EqualTo(fastMessage.MsgSize));

        var slowMessage = new MsgState { StateStream = stream, ForceSendReliably = true };
        var delayedSend = manager.SendGameState(slowMessage, slowChannel, true);
        Assert.That(delayedSend.Result, Is.EqualTo(NetSendResult.Queued));
        Assert.That(delayedSend.Accepted, Is.True, "An asynchronously drained reliable window can still reserve a state.");
        Assert.That(window.QueuedSendsCount, Is.EqualTo(1));
        Assert.That(peer.Statistics.SentPackets, Is.Zero, "Admission does not establish a socket send or an ACK.");

        config.MaximumPendingSendBytesPerConnection = 2048;
        var reservations = peer.OutgoingReservedBytes;
        var rejected = new MsgState { StateStream = stream, ForceSendReliably = true };
        var refused = manager.SendGameState(rejected, slowChannel, true);
        Assert.That(refused.Result, Is.EqualTo(NetSendResult.QueueFull));
        Assert.That(refused.Accepted, Is.False);
        Assert.That(refused.Retryable, Is.True);
        Assert.That(slow.m_status, Is.EqualTo(NetConnectionStatus.Connected));
        Assert.That(rejected.HasWritten, Is.True, "Serialization alone cannot confirm transport admission.");
        Assert.That(peer.OutgoingReservedBytes, Is.EqualTo(reservations));
        Assert.That(NetManager.CheckStateSendCapacity(fastChannel, fastMessage.MsgSize), Is.EqualTo(NetManager.StateSendBlock.None));
        Assert.That(manager.SendGameState(new MsgState { StateStream = stream, ForceSendReliably = true }, fastChannel, true)
            .Accepted, Is.True);

        window.Reset();
        Assert.That(NetManager.CheckStateSendCapacity(slowChannel, 0), Is.EqualTo(NetManager.StateSendBlock.None));
        var recovered = manager.SendGameState(new MsgState { StateStream = stream, ForceSendReliably = true },
            slowChannel, true);
        Assert.That(recovered.Accepted, Is.True);
        Assert.That(window.QueuedSendsCount, Is.EqualTo(1));

        config.MaximumPendingSendBytesPerConnection = 1;
        manager.ServerSendMessage(new MsgStateLeavePvs { Entities = [], ChunkEntities = [] }, slowChannel);
        Assert.That(slow.m_status, Is.EqualTo(NetConnectionStatus.Disconnecting),
            "The normal reliable path still fails explicitly when the transport cannot admit the packet.");

        window.Reset();
        fastSender.Reset();
        Assert.That(peer.OutgoingReservedBytes, Is.Zero);

        (NetConnection, INetChannel) MakeChannel(int port)
        {
            var connection = new NetConnection(peer, new IPEndPoint(IPAddress.Loopback, port))
            {
                m_status = NetConnectionStatus.Connected,
                m_visibleStatus = NetConnectionStatus.Connected,
            };
            var type = typeof(NetManager).GetNestedType("NetChannel", BindingFlags.NonPublic)!;
            var channel = (INetChannel) Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [manager, connection, new NetUserData(new NetUserId(Guid.NewGuid()), "test"), LoginType.Guest], null)!;
            return (connection, channel);
        }
    }
}
