using System;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Serialization;

namespace Robust.UnitTesting.Shared.Networking;

public sealed class EncryptionQueueDiagnosticsTest
{
    [TestCase("MessageSlots", 0, 0)]
    [TestCase("ConnectionBytes", 32L * 1024 * 1024, 0)]
    [TestCase("ServerBytes", 0, 256L * 1024 * 1024)]
    [TestCase("ConnectionBytes+ServerBytes", 32L * 1024 * 1024, 256L * 1024 * 1024)]
    [TestCase("Closed", 0, 0)]
    public void RejectionLogsLimitAndPendingTypes(string limit, long connectionBytes, long serverBytes)
    {
        var logs = new Mock<ISawmill>();
        var manager = new NetManager();
        SetManagerField("_logger", logs.Object);
        SetManagerField("_loggerPacket", Mock.Of<ISawmill>());
        SetManagerField("_serializer", Mock.Of<IRobustSerializer>());
        SetManagerField("_initialized", true);
        SetManagerField("_mainThreadId", Environment.CurrentManagedThreadId);
        typeof(NetManager).GetProperty(nameof(NetManager.IsServer))!.SetValue(manager, true);
        manager.StringTable.Strings.Add(1, nameof(MsgEntity));
        manager.StringTable.Strings.Add(2, nameof(MsgStateLeavePvs));

        var peer = new NetPeer(new NetPeerConfiguration("encryption-queue-diagnostics"));
        var (connection, channel) = CreateChannel(1213);
        manager.ServerSendMessage(new MsgEntity
        {
            Type = EntityMessageType.SystemMessage,
            SystemMessage = new PendingEvent(),
        }, channel);

        // Model the occupied byte budget without allocating hundreds of MiB.
        if (connectionBytes != 0)
            channel.GetType().GetField("PendingEncryptionBytes")!.SetValue(channel, connectionBytes);
        if (serverBytes != 0)
        {
            var (_, otherChannel) = CreateChannel(1214);
            manager.ServerSendMessage(new MsgStateLeavePvs { Entities = [], ChunkEntities = [] }, otherChannel);
            SetManagerField("_encryptionBytes", serverBytes);
        }

        if (limit == "Closed")
        {
            typeof(NetManager).GetMethod("CompleteEncryptionChannel", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [channel]);
        }

        manager.ServerSendMessage(new MsgEntity
        {
            Type = EntityMessageType.SystemMessage,
            SystemMessage = new RefusedEvent(),
        }, channel);

        var warning = logs.Invocations.Single(call => call.Method.Name == nameof(ISawmill.Warning));
        var line = (string) warning.Arguments[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(line, Does.Contain($"limit={limit} "));
            Assert.That(line, Does.Contain($"message={typeof(MsgEntity).FullName} event={typeof(RefusedEvent).FullName} "));
            Assert.That(line, Does.Contain("queued_slots_sample=1/1 connection_pending=[count=1,"));
            Assert.That(line, Does.Contain($"{typeof(PendingEvent).FullName}(count=1,bytes="));
            Assert.That(line, Does.Not.Contain($"{typeof(RefusedEvent).FullName}(count="));
            Assert.That(connection.m_status, Is.EqualTo(NetConnectionStatus.Disconnecting));
            if (serverBytes != 0)
            {
                Assert.That(line, Does.Contain("server_pending_sample=[count=2,"));
                Assert.That(line, Does.Contain($"{typeof(MsgStateLeavePvs).FullName}(count=1,bytes="));
            }
        }

        void SetManagerField(string name, object value)
        {
            typeof(NetManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, value);
        }

        (NetConnection, INetChannel) CreateChannel(int port)
        {
            var connection = new NetConnection(peer, new IPEndPoint(IPAddress.Loopback, port))
            {
                m_status = NetConnectionStatus.Connected,
                m_visibleStatus = NetConnectionStatus.Connected,
            };
            var type = typeof(NetManager).GetNestedType("NetChannel", BindingFlags.NonPublic)!;
            var netChannel = (INetChannel) Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [manager, connection, new NetUserData(new NetUserId(Guid.NewGuid()), "test"), LoginType.Guest], null)!;

            // Use the real bounded channel with no worker, so the slot stays occupied.
            var itemType = typeof(NetManager).GetNestedType("EncryptChannelItem", BindingFlags.NonPublic)!;
            var create = typeof(Channel).GetMethod(nameof(Channel.CreateBounded), [typeof(int)])!;
            var queue = create.MakeGenericMethod(itemType).Invoke(null, [1])!;
            var reader = queue.GetType().GetProperty("Reader")!.GetValue(queue);
            var writer = queue.GetType().GetProperty("Writer")!.GetValue(queue);
            var diagnosticsType = typeof(NetManager).GetNestedType("EncryptionQueueDiagnostics", BindingFlags.NonPublic)!;
            var diagnostics = Activator.CreateInstance(diagnosticsType, reader, 1)!;
            type.GetField("EncryptionDiagnostics")!.SetValue(netChannel, diagnostics);
            type.GetField("EncryptionChannel")!.SetValue(netChannel, writer);
            var registry = typeof(NetManager).GetField("_encryptionQueues", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(manager)!;
            registry.GetType().GetMethod("TryAdd")!.Invoke(registry, [diagnostics, (byte) 0]);
            return (connection, netChannel);
        }
    }

    private sealed class PendingEvent : EntityEventArgs;
    private sealed class RefusedEvent : EntityEventArgs;
}
