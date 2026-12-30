using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture, NonParallelizable]
public sealed class PvsSnapshotRetryTest : RobustIntegrationTest
{
    [TestCase(30, 0, 30)]
    [TestCase(30, 83, 30)]
    [TestCase(30, 301, 37)]
    [TestCase(60, 500, 120)]
    [TestCase(30, 2000, 150)]
    public void FirstRetryAllowsForRoundTripTime(int tickRate, int pingMs, int expectedTicks)
    {
        Assert.That(PvsSystem.FirstSnapshotRetryDelay((uint) tickRate, pingMs), Is.EqualTo(expectedTicks));
    }

    [Test]
    public void ReuseOnlyCompletedSmallSessionPayloads()
    {
        var session = new PvsSession(Mock.Of<ICommonSession>(), null!);
        var other = new PvsSession(Mock.Of<ICommonSession>(), null!);
        try
        {
            var first = session.RentPayload();
            first.Write(new byte[24000]);
            session.ReturnPayload(first);
            using var separate = other.RentPayload();
            Assert.That(separate, Is.Not.SameAs(first));
            var next = session.RentPayload();
            Assert.That(next, Is.SameAs(first));
            Assert.That(next.Length, Is.Zero);
            Assert.That(next.Position, Is.Zero);
            using (var buffer = PvsWriteBuffer.Rent(next))
            {
                buffer.WriteByte(42);
                buffer.Flush();
            }
            Assert.That(next.Length, Is.EqualTo(1));
            Assert.That(next.GetBuffer()[0], Is.EqualTo(42));
            next.Write(new byte[256 * 1024]);
            session.ReturnPayload(next);
            Assert.That(next.CanWrite, Is.False);
            var active = session.RentPayload();
            session.StateStream = active;
            session.ClearPayloads();
            Assert.That(active.CanWrite, Is.False);
            var idle = session.RentPayload();
            session.ReturnPayload(idle);
            session.ClearPayloads();
            Assert.That(idle.CanWrite, Is.False);
        }
        finally
        {
            session.ClearPayloads();
            other.ClearPayloads();
        }
    }

    [Test]
    public void SessionPayloadReuseReducesSteadyStateAllocations()
    {
        var session = new PvsSession(Mock.Of<ICommonSession>(), null!);
        var bytes = new byte[16384];
        long Measure(bool reuse)
        {
            var start = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 2048; i++)
            {
                var payload = reuse ? session.RentPayload() : RobustMemoryManager.GetMemoryStream();
                payload.Write(bytes);
                _ = payload.GetBuffer();
                if (reuse)
                    session.ReturnPayload(payload);
                else
                    payload.Dispose();
            }
            return GC.GetAllocatedBytesForCurrentThread() - start;
        }

        try
        {
            Measure(false);
            Measure(true);
            var before = Measure(false);
            var after = Measure(true);
            TestContext.Out.WriteLine($"PVS_PAYLOAD packets=2048 before={before} after={after}");
            Assert.That(after, Is.LessThan(before));
        }
        finally
        {
            session.ClearPayloads();
        }
    }

    [Test]
    public void RecoveryWaitEndsOnFreshAckFullRequestOrDeadline()
    {
        var sent = new GameTick(5500000);
        var data = new PvsSession(Mock.Of<ICommonSession>(), null!)
        {
            LastReceivedAck = sent - 100, LastRecoverySend = sent,
        };
        Assert.That(data.WaitingForRecovery(sent + 7, 30, 60), Is.True);
        Assert.That(data.WaitingForRecovery(sent + 8, 30, 60), Is.False);
        data.RequestedFull = true;
        Assert.That(data.WaitingForRecovery(sent + 1, 30, 60), Is.False);
        data.RequestedFull = false;
        data.LastReceivedAck = sent - 59;
        Assert.That(data.WaitingForRecovery(sent + 1, 30, 60), Is.False);
        data.LastReceivedAck = sent;
        Assert.That(data.WaitingForRecovery(sent + 2, 30, 1), Is.False);
    }

    [Test]
    public void RefusedStateRetriesAreBoundedByDelayAttemptsAndTime()
    {
        var retry = new PvsAdmissionRetry();
        var refused = new GameTick(10);
        Assert.That(retry.RecordRefusal(NetSendResult.QueueFull, refused, 30), Is.True);
        Assert.That(retry.Waiting(new GameTick(16)), Is.True);
        Assert.That(retry.Waiting(new GameTick(17)), Is.False);
        Assert.That(retry.Expired(new GameTick(159)), Is.False);
        Assert.That(retry.Expired(new GameTick(160)), Is.True);
        Assert.That(retry.LastRefusal, Is.EqualTo(NetSendResult.QueueFull));

        for (var i = 1u; i < 7; i++)
            Assert.That(retry.RecordRefusal(NetSendResult.Dropped, refused + i * 7, 30), Is.True);
        Assert.That(retry.RecordRefusal(NetSendResult.Dropped, refused + 7 * 7, 30), Is.False);
        Assert.That(retry.LastRefusal, Is.EqualTo(NetSendResult.Dropped));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CooldownThenBuildUsesRealAckAndRetainsFullRequest(bool requestedFull)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitRunTicks(12);
        PvsSession data = null!;
        PvsSystem pvs = null!;
        var retriesAfterTicks = 0;
        var receivedAck = new GameTick(5);
        var previousSnapshot = new GameTick(4);
        var serialize = typeof(PvsSystem).GetMethod("SerializeSessionState", BindingFlags.NonPublic | BindingFlags.Instance)!;

        await server.WaitPost(() =>
        {
            pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            server.CfgMan.SetCVar(Robust.Shared.CVars.NetPVS, false);
            var channel = new Mock<INetChannel>();
            channel.Setup(c => c.CanSendImmediately(NetDeliveryMethod.ReliableUnordered, 0)).Returns(true);
            var session = new Mock<ICommonSession>();
            session.SetupGet(s => s.Channel).Returns(channel.Object);
            data = new PvsSession(session.Object, null!)
            {
                RequestedFull = requestedFull, LastReceivedAck = receivedAck, PendingSnapshotTick = previousSnapshot,
            };
            retriesAfterTicks = Math.Max(1, server.Timing.TickRate / 4);
            data.AdmissionRetry.RecordRefusal(NetSendResult.QueueFull, server.Timing.CurTick, server.Timing.TickRate);
            serialize.Invoke(pvs, [data, false]);
            Assert.That(data.StateStream, Is.Null);
            Assert.That(data.Timing.WaitingForAdmission, Is.True);
            Assert.That(data.RequestedFull, Is.EqualTo(requestedFull));
            Assert.That(data.PendingSnapshotTick, Is.EqualTo(previousSnapshot));
            Assert.That(data.LastReceivedAck, Is.EqualTo(receivedAck));
        });

        await server.WaitRunTicks(retriesAfterTicks);
        await server.WaitPost(() =>
        {
            pvs.ProcessDisconnections();
            serialize.Invoke(pvs, [data, false]);
            using var stream = data.StateStream;
            Assert.That(stream, Is.Not.Null);
            Assert.That(data.FromTick, Is.EqualTo(requestedFull ? GameTick.Zero : receivedAck));
            Assert.That(data.PendingSnapshotTick, Is.EqualTo(previousSnapshot));
            Assert.That(data.LastReceivedAck, Is.EqualTo(receivedAck));
            Assert.That(data.RequestedFull, Is.EqualTo(requestedFull));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailedPayloadWriterReleasesStatesAndDoesNotPublishAPartialPacket(bool full)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitRunTicks(12);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            server.CfgMan.SetCVar(Robust.Shared.CVars.NetPVS, false);
            var map = server.System<Robust.Shared.GameObjects.SharedMapSystem>().CreateMap();
            server.EntMan.SpawnEntity(null, new Robust.Shared.Map.EntityCoordinates(map, System.Numerics.Vector2.Zero));
            var channel = new Mock<INetChannel>();
            channel.Setup(c => c.CanSendImmediately(NetDeliveryMethod.ReliableUnordered, 0)).Returns(true);
            var session = new Mock<ICommonSession>();
            session.SetupGet(s => s.Channel).Returns(channel.Object);
            session.SetupGet(s => s.UserId).Returns(new NetUserId(Guid.NewGuid()));
            var data = new PvsSession(session.Object, null!)
            {
                RequestedFull = full, LastReceivedAck = new GameTick(5), FullResyncTick = new GameTick(4),
            };
            var field = typeof(PvsSystem).GetField("_serializer", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var original = field.GetValue(pvs);
            var failing = new Mock<Robust.Shared.Serialization.IRobustSerializer>();
            System.IO.Stream? payload = null;
            System.Collections.Generic.List<Robust.Shared.GameObjects.ComponentChange>[]? changes = null;
            failing.Setup(s => s.SerializeDirect(It.IsAny<System.IO.Stream>(), It.IsAny<Robust.Shared.GameStates.GameState>()))
                .Callback<System.IO.Stream, Robust.Shared.GameStates.GameState>((stream, state) =>
                {
                    payload = stream;
                    changes = state.EntityStates.Value.Select(e =>
                        (System.Collections.Generic.List<Robust.Shared.GameObjects.ComponentChange>)e.ComponentChanges.Value).ToArray();
                    stream.WriteByte(123);
                    throw new System.IO.InvalidDataException("Intentional payload writer failure.");
                });
            try
            {
                field.SetValue(pvs, failing.Object);
                var method = typeof(PvsSystem).GetMethod("SerializeSessionState", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var error = Assert.Throws<TargetInvocationException>(() => method.Invoke(pvs, [data, false]));
                Assert.That(error!.InnerException, Is.TypeOf<System.IO.InvalidDataException>());
                Assert.That(changes, Is.Not.Null.And.Not.Empty);
                foreach (var list in changes!) Assert.That(list, Is.Empty);
                Assert.That(payload!.CanWrite, Is.False);
                Assert.That(data.StateStream, Is.Null);
                Assert.That(data.States, Is.Empty);
                Assert.That(data.ToSend, Is.Null);
                Assert.That(data.LastSent, Is.Null);
                Assert.That(data.RequestedFull, Is.EqualTo(full));
                Assert.That(data.FullResyncTick, Is.EqualTo(new GameTick(4)));
                Assert.That(data.LastReceivedAck, Is.EqualTo(new GameTick(5)), "Failure cannot invent an acknowledgement.");
            }
            finally { field.SetValue(pvs, original); }
        });
    }

    [TestCase(0)] // No bulk snapshot.
    [TestCase(1)] // A bulk snapshot is still being transferred.
    [TestCase(2)] // The snapshot has already been acknowledged.
    public async Task RetryWaitsForTheTransportToDrainWithoutInventingAnAck(int snapshotState)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        await RunTicksSync(pair.Server, pair.Client, 10);
        await pair.Server.WaitAssertion(() =>
        {
            var channel = new Mock<INetChannel>(MockBehavior.Strict);
            var writable = false;
            channel.Setup(c => c.CanSendImmediately(NetDeliveryMethod.ReliableUnordered, 0)).Returns(() => writable);
            channel.SetupGet(c => c.Ping).Returns((short) 83);
            var session = new Mock<ICommonSession>(MockBehavior.Strict);
            session.SetupGet(s => s.Channel).Returns(channel.Object);
            // Deferred serialization only needs the per-session lists; it must not access entity memory.
            var data = new PvsSession(session.Object, null!)
            {
                LastReceivedAck = new GameTick(snapshotState == 2 ? 9u : 5u),
                PendingSnapshotTick = new GameTick(snapshotState == 0 ? 0u : 9u),
                SnapshotRetryTick = new GameTick(1), // Expired while the reliable transfer was still blocked.
                EarlySnapshotRetryTick = new GameTick(1),
            };
            var pvs = pair.Server.System<PvsSystem>();
            var serialize = typeof(PvsSystem).GetMethod("SerializeSessionState", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var now = pair.Server.Timing.CurTick;
            var originalAck = data.LastReceivedAck;
            var originalPending = data.PendingSnapshotTick;
            serialize.Invoke(pvs, [data, false]);
            Assert.That(data.Timing.Deferred, Is.True);
            Assert.That(data.LastReceivedAck, Is.EqualTo(originalAck));
            Assert.That(data.PendingSnapshotTick, Is.EqualTo(originalPending));
            if (snapshotState != 1)
            {
                Assert.That(data.EarlySnapshotRetryTick, Is.Null);
                Assert.That(data.SnapshotRetryTick, Is.EqualTo(new GameTick(1)));
                return;
            }

            Assert.That(data.SnapshotRetryTick, Is.GreaterThan(now),
                "Do not immediately enqueue another bulk state after the expired transfer drains.");
            var deadline = data.SnapshotRetryTick;
            var early = data.EarlySnapshotRetryTick;
            Assert.That(early, Is.EqualTo(now + pair.Server.Timing.TickRate));
            writable = true;
            serialize.Invoke(pvs, [data, false]);
            Assert.That(data.Timing.Deferred, Is.True, "Leave time for the actual game-state ACK after transport recovery.");
            Assert.That(data.SnapshotRetryTick, Is.EqualTo(deadline), "A writable transport must not keep extending the timeout.");
            Assert.That(data.EarlySnapshotRetryTick, Is.EqualTo(early));
            Assert.That(data.LastReceivedAck, Is.EqualTo(originalAck));
        });
    }
}
