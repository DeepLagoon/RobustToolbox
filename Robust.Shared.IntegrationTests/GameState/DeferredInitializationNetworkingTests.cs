using System.Linq;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
internal sealed class DeferredInitializationNetworkingTests : RobustIntegrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void CancellingAnAllocatedHierarchyUnlinksBothParentRepresentations(bool attached)
    {
        var simulation = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = simulation.Resolve<IEntityManager>();
        var map = simulation.CreateMap();
        var parent = entities.SpawnEntity(null, new EntityCoordinates(map.Uid, Vector2.Zero));
        var cancelled = entities.CreateEntityUninitialized(null);
        var transform = entities.GetComponent<TransformComponent>(cancelled);
        if (attached)
            entities.System<SharedTransformSystem>().SetCoordinates(cancelled, new EntityCoordinates(parent, Vector2.Zero));
        else
            transform._parent = parent; // Deserializer form, before hierarchy initialization.
        var child = entities.CreateEntityUninitialized(null, new EntityCoordinates(cancelled, Vector2.Zero));
        Assert.That(entities.GetComponent<TransformComponent>(parent).ChildCount, Is.EqualTo(attached ? 1 : 0));
        Assert.DoesNotThrow(() => entities.DeleteEntity(cancelled));
        Assert.That(entities.Deleted(cancelled), Is.True);
        Assert.That(entities.Deleted(child), Is.True);
        Assert.That(entities.Deleted(parent), Is.False);
        Assert.That(entities.GetComponent<TransformComponent>(parent).ChildCount, Is.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AllocationIsHiddenUntilInitializedAndThenReceivesItsOriginalState(bool pvs)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        using var client = StartClient(new ClientIntegrationOptions { Pool = false });
        await Task.WhenAll(server.WaitIdleAsync(), client.WaitIdleAsync());
        client.SetConnectTarget(server);
        client.Post(() => client.ResolveDependency<IClientNetManager>().ClientConnect(null!, 0, null!));
        server.Post(() => server.CfgMan.SetCVar(CVars.NetPVS, pvs));
        await RunTicks();

        EntityUid map = default, deferred = default, cancelled = default;
        NetEntity deferredNet = default, cancelledNet = default;
        await server.WaitPost(() =>
        {
            map = server.System<SharedMapSystem>().CreateMap();
            var viewer = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, viewer);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicks();
        await server.WaitPost(() =>
        {
            deferred = server.EntMan.CreateEntityUninitialized(null, new EntityCoordinates(map, Vector2.One));
            deferredNet = server.EntMan.GetNetEntity(deferred);
            server.EntMan.System<MetaDataSystem>().SetEntityName(deferred, "loaded before the ACK");
            cancelled = server.EntMan.CreateEntityUninitialized(null, new EntityCoordinates(map, Vector2.Zero));
            cancelledNet = server.EntMan.GetNetEntity(cancelled);
        });
        await RunTicks();
        await client.WaitAssertion(() =>
        {
            Assert.That(client.EntMan.TryGetEntity(deferredNet, out _), Is.False);
            Assert.That(client.EntMan.TryGetEntity(cancelledNet, out _), Is.False);
        });
        await server.WaitPost(() =>
        {
            server.EntMan.DeleteEntity(cancelled);
            server.EntMan.InitializeAndStartEntity(deferred);
        });
        await RunTicks();
        await client.WaitAssertion(() =>
        {
            Assert.That(client.EntMan.TryGetEntity(deferredNet, out var received), Is.True);
            Assert.That(client.EntMan.GetComponent<MetaDataComponent>(received!.Value).EntityName,
                Is.EqualTo("loaded before the ACK"));
            Assert.That(client.EntMan.GetComponent<TransformComponent>(received.Value).LocalPosition, Is.EqualTo(Vector2.One));
            Assert.That(client.EntMan.TryGetEntity(cancelledNet, out _), Is.False);
        });

        async Task RunTicks()
        {
            for (var tick = 0; tick < 20; tick++)
            {
                await server.WaitRunTicks(1);
                await client.WaitRunTicks(1);
            }
        }
    }
}
