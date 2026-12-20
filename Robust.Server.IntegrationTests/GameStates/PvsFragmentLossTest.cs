using System.Reflection;
using System.Numerics;
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsFragmentLossTest : RobustIntegrationTest
{
    [Test]
    public void EarlyRecoveryRequiresLargeDeltaAndStalledProgress()
    {
        var now = new GameTick(495000);
        var data = new PvsSession(Mock.Of<ICommonSession>(), null!)
        {
            LastReceivedAck = now - 12,
            LastAckProgressTick = now - 8,
            LastWireBytes = 12 * 1024,
        };
        Assert.That(data.NeedsEarlyRecovery(now, 30), Is.True);
        Assert.That(data.NeedsEarlyRecovery(now - 1, 30), Is.False);
        data.LastWireBytes--;
        Assert.That(data.NeedsEarlyRecovery(now, 30), Is.False);
        data.LastWireBytes = MsgState.BulkStateThreshold;
        Assert.That(data.NeedsEarlyRecovery(now, 30), Is.False);
        data.LastWireBytes--;
        data.LastRecoverySend = now - 5;
        Assert.That(data.NeedsEarlyRecovery(now, 30), Is.False);
        data.LastRecoverySend = GameTick.Zero;
        data.PendingSnapshotTick = now - 1;
        Assert.That(data.NeedsEarlyRecovery(now, 30), Is.False);
        data.PendingSnapshotTick = GameTick.Zero;
        data.LastReceivedAck = now - 28;
        data.LastAckProgressTick = now - 1;
        Assert.That(data.NeedsEarlyRecovery(now, 30), Is.False, "Steady progress with a long RTT.");
        data.LastReceivedAck = GameTick.Zero;
        data.LastAckProgressTick = GameTick.Zero;
        Assert.That(data.NeedsEarlyRecovery(now, 30), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingUnreliableFragmentsRecoverBeforeVisibilityHistoryExpires(bool asynchronous)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityCoordinates near = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asynchronous);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 60);
            near = new EntityCoordinates(server.System<SharedMapSystem>().CreateMap(), Vector2.One);
            var viewer = server.EntMan.SpawnAttachedTo(null, near);
            var player = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(player, viewer);
            server.PlayerMan.JoinGame(player);
        });
        await RunTicksSync(server, client, 15);

        var callbacks = (Dictionary<Type, ProcessMessage>) client.NetMan.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client.NetMan)!;
        var receive = callbacks[typeof(MsgState)];
        var reliable = new HashSet<GameTick>();
        var lost = 0;
        var resumed = false;
        var firstReliable = GameTick.Zero;
        var baseline = GameTick.Zero;
        var names = new Dictionary<NetEntity, string>();
        try
        {
            await client.WaitPost(() =>
            {
                callbacks[typeof(MsgState)] = message =>
                {
                    var tick = ((MsgState) message).State.ToSequence;
                    if (!resumed && !reliable.Contains(tick))
                    {
                        // Losing a single fragment prevents dispatch of the whole unreliable state.
                        lost++;
                        return;
                    }
                    resumed = true;
                    receive(message);
                };
            });
            await server.WaitPost(() =>
            {
                var random = new Random(241);
                var bytes = new byte[512];
                for (var i = 0; i < 40; i++)
                {
                    var uid = server.EntMan.SpawnAttachedTo(null, near);
                    random.NextBytes(bytes);
                    var name = Convert.ToHexString(bytes);
                    server.System<MetaDataSystem>().SetEntityName(uid, name);
                    names.Add(server.EntMan.GetNetEntity(uid), name);
                }
            });
            for (var step = 0; step < 26; step++)
            {
                await server.WaitRunTicks(1);
                await server.WaitPost(() =>
                {
                    var pvs = server.System<PvsSystem>();
                    pvs.ProcessDisconnections();
                    var data = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                    if (baseline == GameTick.Zero)
                    {
                        baseline = data.LastReceivedAck;
                        Assert.That(data.LastWireBytes, Is.InRange(12 * 1024, MsgState.BulkStateThreshold - 1));
                    }
                    if (data.ForceSendReliably && reliable.Add(data.LastSerializedTick) && firstReliable == GameTick.Zero)
                        firstReliable = data.LastSerializedTick;
                });
                await client.WaitRunTicks(1);
            }
            Assert.That(lost, Is.Positive);
            Assert.That(reliable, Has.Count.EqualTo(1));
            Assert.That(firstReliable, Is.GreaterThan(baseline).And.LessThan(baseline + PvsSystem.DirtyBufferSize));
            await server.WaitAssertion(() =>
            {
                var data = server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(data.LastReceivedAck, Is.GreaterThanOrEqualTo(firstReliable));
            });
            await client.WaitAssertion(() =>
            {
                foreach (var (net, name) in names)
                {
                    Assert.That(client.EntMan.TryGetEntity(net, out var uid), Is.True);
                    Assert.That(client.MetaData(uid!.Value).EntityName, Is.EqualTo(name));
                }
            });
        }
        finally
        {
            await client.WaitPost(() => callbacks[typeof(MsgState)] = receive);
        }
    }
}
