using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsAckSchedulingTest : RobustIntegrationTest
{
    [Test]
    public async Task ReplacingSerializationSnapshotDoesNotLeaveAckAssignedToAnAbsentWorker()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(3);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            pvs.CacheSessionData(sessions);
            // Replace the set within the same tick: a tick stamp alone would be insufficient.
            pvs.CacheSessionData(new[] { sessions[0], sessions[2] });
            pvs.PendingAcks.Clear();
            foreach (var session in sessions) pvs.PendingAcks.Add(session);
            typeof(PvsSystem).GetMethod("ProcessQueuedAcks", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(pvs, null);
            Assert.That(pvs.PlayerData[sessions[0]].QueuedAck, Is.True);
            Assert.That(pvs.PlayerData[sessions[2]].QueuedAck, Is.True);
            Assert.That(pvs.PlayerData[sessions[1]].QueuedAck, Is.False,
                "A session outside the serialization snapshot must consume its ACK immediately.");
            Assert.That(pvs.PendingAcks, Is.Empty);
            pvs.CacheSessionData(sessions);
        });
    }
}
