using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsUpdateBudgetTest : RobustIntegrationTest
{
    [Test]
    public async Task VisibilityAckCannotAcknowledgeWithheldStateOrAResumedPacketThatWasLost()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(2);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            pvs.CacheSessionData(sessions);
            var map = server.System<SharedMapSystem>().CreateMap();
            var uid = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var index = server.EntMan.GetComponent<MetaDataComponent>(uid).PvsData;
            var session = pvs.PlayerData[sessions[0]];
            ref var data = ref session.DataMemory.GetRef(index.Index);
            data.EntityLastAcked = new GameTick(10);
            session.PendingUpdates.Add(index, new(new GameTick(10), new GameTick(11), GameTick.Zero));
            PvsSystem.AcknowledgeEntityUpdate(session, index, ref data, new GameTick(14));
            Assert.That(data.EntityLastAcked, Is.EqualTo(new GameTick(10)));
            session.PendingUpdates[index] = session.PendingUpdates[index] with { Sent = new GameTick(15) };
            PvsSystem.AcknowledgeEntityUpdate(session, index, ref data, new GameTick(14));
            Assert.That(data.EntityLastAcked, Is.EqualTo(new GameTick(10)));
            PvsSystem.AcknowledgeEntityUpdate(session, index, ref data, new GameTick(16));
            Assert.That(data.EntityLastAcked, Is.EqualTo(new GameTick(16)));
            Assert.That(session.PendingUpdates, Is.Empty);
            Assert.That(pvs.PlayerData[sessions[1]].DataMemory.GetRef(index.Index).EntityLastAcked, Is.EqualTo(GameTick.Zero));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DeferredVisibleChangesArriveAndBudgetRecoveryDoesNotLoseThem(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var entities = new EntityUid[40];
        var net = new NetEntity[entities.Length];
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            var map = server.System<SharedMapSystem>().CreateMap();
            var viewer = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, viewer);
            server.PlayerMan.JoinGame(session);
            for (var i = 0; i < entities.Length; i++)
            {
                entities[i] = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, new Vector2(11, i * .01f)));
                net[i] = server.EntMan.GetNetEntity(entities[i]);
            }
        });
        await RunTicksSync(server, client, 30);
        foreach (var recover in new[] { false, true })
        {
            var expected = recover ? "recovered" : "budgeted";
            await server.WaitPost(() =>
            {
                server.CfgMan.SetCVar(PvsUpdateCVars.Limit, 1);
                for (var i = 0; i < entities.Length; i++)
                    server.System<MetaDataSystem>().SetEntityName(entities[i], expected + i);
            });
            await RunTicksSync(server, client, 1);
            if (recover) await server.WaitPost(() => server.CfgMan.SetCVar(PvsUpdateCVars.Limit, 0));
            await RunTicksSync(server, client, 20);
            await client.WaitAssertion(() =>
            {
                for (var i = 0; i < net.Length; i++)
                {
                    var metadata = client.MetaData(client.EntMan.GetEntity(net[i]));
                    Assert.That(metadata.EntityName, Is.EqualTo(expected + i));
                    Assert.That(metadata.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
                }
            });
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LateVisibilityAckAfterLeavingCannotHideAChangeOnReentry(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var entities = new EntityUid[12];
        var net = new NetEntity[entities.Length];
        var viewer = EntityUid.Invalid;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            var map = server.System<SharedMapSystem>().CreateMap();
            viewer = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, viewer);
            server.PlayerMan.JoinGame(session);
            for (var i = 0; i < entities.Length; i++)
            {
                entities[i] = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(11, i * .01f)));
                net[i] = server.EntMan.GetNetEntity(entities[i]);
            }
        });
        await RunTicksSync(server, client, 30);

        var states = server.ResolveDependency<IServerGameStateManager>();
        var ack = states.ClientAck!;
        var heldTick = GameTick.Zero;
        var received = false;
        try
        {
            await server.WaitPost(() =>
            {
                server.CfgMan.SetCVar(PvsUpdateCVars.Limit, 1);
                heldTick = server.Timing.CurTick;
                states.ClientAck = (session, tick) =>
                {
                    if (tick < heldTick)
                        ack(session, tick);
                    else if (tick == heldTick)
                        received = true;
                };

                for (var i = 0; i < entities.Length; i++)
                    server.System<MetaDataSystem>().SetEntityName(entities[i], $"new-{i}");
            });
            await RunTicksSync(server, client, 1);
            await server.WaitAssertion(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var data = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(data.LastSerializedTick, Is.EqualTo(heldTick));
                Assert.That(data.PendingUpdates, Is.Not.Empty);
                // Only move the eye. The withheld objects will not be dirtied again.
                server.System<SharedTransformSystem>().SetLocalPosition(viewer, new Vector2(200, 200));
            });
            await RunTicksSync(server, client, 5);
            await server.WaitAssertion(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var session = server.PlayerMan.Sessions.Single();
                Assert.That(pvs.PlayerData[session].PendingUpdates, Is.Empty);
                Assert.That(received, Is.True);
                ack(session, heldTick);
            });
            await RunTicksSync(server, client, 1);
        }
        finally
        {
            await server.WaitPost(() => states.ClientAck = ack);
        }

        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(PvsUpdateCVars.Limit, 0);
            server.System<SharedTransformSystem>().SetLocalPosition(viewer, Vector2.Zero);
        });
        await RunTicksSync(server, client, 20);
        await client.WaitAssertion(() =>
        {
            for (var i = 0; i < net.Length; i++)
            {
                var metadata = client.MetaData(client.EntMan.GetEntity(net[i]));
                Assert.That(metadata.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
                Assert.That(metadata.EntityName, Is.EqualTo($"new-{i}"));
            }
        });
    }
}
