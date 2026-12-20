using System.Numerics;
using System.Reflection;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsRecoveryTest : RobustIntegrationTest
{
    [Test]
    public async Task StaleOverflowDoesNotHideAnExactBufferedAck()
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid viewer = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            var map = server.System<SharedMapSystem>().CreateMap();
            viewer = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, viewer);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 16);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
            var index = server.EntMan.GetComponent<MetaDataComponent>(viewer).PvsData;
            var tick = session.LastSerializedTick;
            Assert.That(session.PreviouslySent[tick], Does.Contain(index));
            ref var data = ref session.DataMemory.GetRef(index.Index);
            data.EntityLastAcked = tick - 3;
            session.LastReceivedAck = tick;
            session.Overflow = (tick - 2, []);
            typeof(PvsSystem).GetMethod("ProcessQueuedAck", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(pvs, [session]);
            Assert.That(session.Overflow, Is.Null);
            Assert.That(data.EntityLastAcked, Is.EqualTo(tick));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingHistoryPreservesOnlyContinuouslyVisibleEntities(bool leftView)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            var map = server.System<SharedMapSystem>().CreateMap();
            var near = new EntityCoordinates(map, Vector2.Zero);
            var player = server.EntMan.SpawnAttachedTo(null, near);
            target = server.EntMan.SpawnAttachedTo(null, near);
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 12);
        await server.WaitPost(() => server.System<MetaDataSystem>().SetEntityName(target, "before-global-ack"));
        await RunTicksSync(server, client, 4);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
            var meta = server.EntMan.GetComponent<MetaDataComponent>(target);
            var now = server.Timing.CurTick;
            session.FromTick = now - 1;
            session.LastSerializedTick = now - 1;
            session.ToSend = [];
            session.Budget = new PvsBudget { EntryBytesLimit = 1, EntryBytesExhausted = true };
            var data = new PvsData
            {
                LastSeen = now - 1,
                EntityLastAcked = now - 7,
                LastLeftView = leftView ? now - 4 : GameTick.Zero,
            };
            Assert.That(meta.EntityLastModifiedTick, Is.GreaterThan(data.EntityLastAcked).And.LessThan(session.FromTick));
            try
            {
                var accepted = (bool) typeof(PvsSystem)
                    .GetMethod("TryAddEntityState", BindingFlags.NonPublic | BindingFlags.Instance)!
                    .Invoke(pvs, [session, target, meta, meta.PvsData, data, meta.EntityLastModifiedTick, session.FromTick])!;
                Assert.That(accepted, Is.EqualTo(!leftView));
                if (leftView)
                {
                    Assert.That(session.ToSend, Is.Empty);
                    return;
                }

                Assert.That(session.ToSend, Does.Contain(meta.PvsData));
                Assert.That(session.Budget.EnteringSent, Is.Zero);
                Assert.That(session.States.Single().ComponentChanges.Value, Is.Not.Empty);
            }
            finally
            {
                pvs.ClearSessionState(session);
                session.ToSend = null;
            }
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ReentryRestoresDisabledCollisionWithoutChangingTheServerBody(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid viewer = default;
        EntityUid target = default;
        EntityCoordinates near = default, far = default;
        NetEntity net = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            var map = server.System<SharedMapSystem>().CreateMap();
            near = new EntityCoordinates(map, Vector2.Zero);
            far = new EntityCoordinates(map, new Vector2(200, 200));
            var entities = server.EntMan;
            viewer = entities.SpawnAttachedTo(null, near);
            target = entities.SpawnAttachedTo(null, near);
            var body = entities.EnsureComponent<PhysicsComponent>(target);
            entities.EnsureComponent<FixturesComponent>(target);
            server.System<FixtureSystem>().CreateFixture(target, "solid",
                new Fixture(new PhysShapeCircle(.4f), 1, 1, true), body: body);
            var physics = server.System<SharedPhysicsSystem>();
            physics.SetBodyType(target, BodyType.Static, body: body);
            physics.SetCanCollide(target, false, body: body);
            entities.Dirty(target, body);
            net = entities.GetNetEntity(target);
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, viewer);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 20);
        GameTick modified = default;
        await client.WaitAssertion(() =>
        {
            var id = client.EntMan.GetEntity(net);
            Assert.That(client.EntMan.GetComponent<PhysicsComponent>(id).CanCollide, Is.False);
        });
        await server.WaitPost(() =>
        {
            modified = server.EntMan.GetComponent<PhysicsComponent>(target).LastModifiedTick;
            server.System<SharedTransformSystem>().SetCoordinates(viewer, far);
        });
        await RunTicksSync(server, client, 10);
        await client.WaitPost(() =>
        {
            var id = client.EntMan.GetEntity(net);
            Assert.That(client.EntMan.GetComponent<MetaDataComponent>(id).Flags.HasFlag(MetaDataFlags.Detached), Is.True);
            // Reproduce drift in the local body without changing the last received state.
            client.System<SharedPhysicsSystem>().SetCanCollide(id, true, dirty: false, force: true);
            Assert.That(client.EntMan.GetComponent<PhysicsComponent>(id).CanCollide, Is.True);
        });
        await server.WaitPost(() => server.System<SharedTransformSystem>().SetCoordinates(viewer, near));
        await RunTicksSync(server, client, 14);
        await server.WaitAssertion(() =>
        {
            var body = server.EntMan.GetComponent<PhysicsComponent>(target);
            Assert.That(body.CanCollide, Is.False);
            Assert.That(body.LastModifiedTick, Is.EqualTo(modified));
        });
        await client.WaitAssertion(() =>
        {
            var id = client.EntMan.GetEntity(net);
            Assert.That(client.EntMan.GetComponent<MetaDataComponent>(id).Flags.HasFlag(MetaDataFlags.Detached), Is.False);
            Assert.That(client.EntMan.GetComponent<PhysicsComponent>(id).CanCollide, Is.False);
        });
    }
}
