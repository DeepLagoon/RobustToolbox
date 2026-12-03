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
}
