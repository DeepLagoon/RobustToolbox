using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture, NonParallelizable]
public sealed class PvsSnapshotRetryTest : RobustIntegrationTest
{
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
            var session = new Mock<ICommonSession>(MockBehavior.Strict);
            session.SetupGet(s => s.Channel).Returns(channel.Object);
            // Deferred serialization only needs the per-session lists; it must not access entity memory.
            var data = new PvsSession(session.Object, null!)
            {
                LastReceivedAck = new GameTick(snapshotState == 2 ? 9u : 5u),
                PendingSnapshotTick = new GameTick(snapshotState == 0 ? 0u : 9u),
                SnapshotRetryTick = new GameTick(1), // Expired while the reliable transfer was still blocked.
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
                Assert.That(data.SnapshotRetryTick, Is.EqualTo(new GameTick(1)));
                return;
            }

            Assert.That(data.SnapshotRetryTick, Is.GreaterThan(now),
                "Do not immediately enqueue another bulk state after the expired transfer drains.");
            var deadline = data.SnapshotRetryTick;
            writable = true;
            serialize.Invoke(pvs, [data, false]);
            Assert.That(data.Timing.Deferred, Is.True, "Leave time for the actual game-state ACK after transport recovery.");
            Assert.That(data.SnapshotRetryTick, Is.EqualTo(deadline), "A writable transport must not keep extending the timeout.");
            Assert.That(data.LastReceivedAck, Is.EqualTo(originalAck));
        });
    }
}
