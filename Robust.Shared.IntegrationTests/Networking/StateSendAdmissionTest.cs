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
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared.Networking;

public sealed class StateSendAdmissionTest
{
    [TestCase(0, false, false)]
    [TestCase(1, false, true)]
    [TestCase(63, false, false)]
    [TestCase(64, false, true)]
    [TestCase(256, false, true)]
    [TestCase(257, false, false)]
    [TestCase(8191, false, true)]
    [TestCase(8192, false, false)]
    [TestCase(65536, false, true)]
    [TestCase(390859, true, true)]
    [TestCase(911490, true, false)]
    public void StatePacketHasOfficialLayoutAndRoomForTransport(int length, bool compressible, bool encrypted)
    {
        const byte id = 42;
        var peer = new NetPeer(new NetPeerConfiguration("pvs-pack") { UseMessageRecycling = true });
        typeof(NetPeer).GetMethod("InitializePools", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(peer, null);
        var input = new byte[length];
        if (!compressible)
            new Random(254).NextBytes(input);
        using var stream = new MemoryStream();
        stream.Write(input);
        using var ctx = new ZStdCompressionContext();
        var msg = new MsgState { StateStream = stream, CompressionContext = ctx };
        var overhead = encrypted ? NetEncryption.EncryptionOverhead : 0;

        // Independently encode the original 299 layout. Neither size estimation
        // nor the new state writer is used to construct this reference.
        var expected = peer.CreateMessage(length + 256);
        expected.Write(id);
        expected.WriteVariableInt32(length);
        if (length > 256)
        {
            var temp = new byte[ZStd.CompressBound(length)];
            var compressed = ctx.Compress2(temp, input);
            expected.WriteVariableInt32(compressed);
            expected.Write(temp.AsSpan(0, compressed));
        }
        else
        {
            expected.WriteVariableInt32(0);
            expected.Write(input);
        }

        foreach (var measure in new[] { true, false })
        {
            msg.MeasureCompression = measure;
            var packet = NetManager.BuildStatePacket(msg, peer, id, overhead, measure, out var timing);
            Assert.That(packet.Data.AsSpan(0, packet.LengthBytes).SequenceEqual(
                expected.Data.AsSpan(0, expected.LengthBytes)), Is.True);
            Assert.That(packet.Data.Length, Is.GreaterThanOrEqualTo(packet.LengthBytes + overhead));
            Assert.That(msg.HasWritten, Is.True);
            Assert.That(msg.MsgSize, Is.EqualTo(expected.LengthBytes));
            Assert.That(msg.ShouldSendReliably(), Is.EqualTo(expected.LengthBytes >= 65536));
            if (measure)
            {
                Assert.That(timing.PacketRequest, Is.EqualTo(packet.LengthBytes + overhead));
                Assert.That(timing.PacketCapacity, Is.EqualTo(packet.Data.Length));
                Assert.That(timing.ScratchRequest, Is.EqualTo(length > 256 ? ZStd.CompressBound(length) : 0));
                Assert.That(timing.ScratchCapacity, Is.GreaterThanOrEqualTo(timing.ScratchRequest));
                Assert.That(timing.BackgroundBefore >= 0, Is.EqualTo(length >= 65536));
                if (compressible)
                    Assert.That(timing.PacketCapacity, Is.LessThan(1024));
            }
            else
                Assert.That(timing, Is.EqualTo(default(NetManager.StatePackTiming)));
            peer.RecycleUnsentMessage(packet);
        }

        var fallback = peer.CreateMessage(1);
        fallback.Write(id);
        msg.WriteToBuffer(fallback, null!);
        Assert.That(fallback.Data.AsSpan(0, fallback.LengthBytes).SequenceEqual(
            expected.Data.AsSpan(0, expected.LengthBytes)), Is.True);
        peer.RecycleUnsentMessage(fallback);
        peer.RecycleUnsentMessage(expected);
    }

    [Test]
    public void FailedPacketWriteReturnsUnsentStorage()
    {
        var peer = new NetPeer(new NetPeerConfiguration("pvs-pack-failure") { UseMessageRecycling = true });
        typeof(NetPeer).GetMethod("InitializePools", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(peer, null);
        using var inaccessible = new MemoryStream(new byte[64]);
        var message = new MsgState { StateStream = inaccessible };
        Assert.Throws<UnauthorizedAccessException>(() =>
            NetManager.BuildStatePacket(message, peer, 42, 0, true, out _));
        Assert.That(message.HasWritten, Is.False);
        var allocated = peer.Statistics.StorageBytesAllocated;
        var next = peer.CreateMessage(MsgState.PacketSize(64, 0));
        Assert.That(peer.Statistics.StorageBytesAllocated, Is.EqualTo(allocated));
        peer.RecycleUnsentMessage(next);
    }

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
        Assert.That(NetManager.CheckStateSendCapacity(slowChannel, 0, out var drained), Is.EqualTo(NetManager.StateSendBlock.ReliableSlots));
        Assert.That(drained, Is.False);
        Assert.That(NetManager.CheckStateSendCapacity(fastChannel, 0, out drained), Is.EqualTo(NetManager.StateSendBlock.None));
        Assert.That(drained, Is.True);

        using var stream = new MemoryStream();
        stream.Write([1, 2, 3]);
        var fastMessage = new MsgState { StateStream = stream, ForceSendReliably = true };
        var fastSend = manager.SendGameState(fastMessage, fastChannel, true);
        Assert.That(fastSend.Accepted, Is.True);
        Assert.That(fastSend.Packing.PacketRequest, Is.EqualTo(fastMessage.MsgSize));
        Assert.That(fastSend.Packing.ScratchRequest, Is.Zero);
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
        Assert.That(NetManager.CheckStateSendCapacity(fastChannel, fastMessage.MsgSize, out drained), Is.EqualTo(NetManager.StateSendBlock.None));
        Assert.That(drained, Is.False, "Free slots do not prove the previous send drained.");
        Assert.That(manager.SendGameState(new MsgState { StateStream = stream, ForceSendReliably = true }, fastChannel, true)
            .Accepted, Is.True);

        window.Reset();
        Assert.That(NetManager.CheckStateSendCapacity(slowChannel, 0, out drained), Is.EqualTo(NetManager.StateSendBlock.None));
        Assert.That(drained, Is.True);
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
