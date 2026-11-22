using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture, NonParallelizable]
public sealed class PvsEntryByteBudgetTest : RobustIntegrationTest
{
    [Test]
    public void DeferralMarkerKeepsThePvsMemoryLayout()
    {
        Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<PvsData>(), Is.EqualTo(16));
        Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<PvsMetadata>(), Is.EqualTo(16));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LargeEntriesRemainBoundedAndRecoverAllChanges(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid map = default, player = default, marker = default;
        EntityUid[] targets = [];
        NetEntity[] net = [];
        string[] descriptions = [];
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            map = server.System<SharedMapSystem>().CreateMap();
            player = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
            marker = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
        });
        await RunTicksSync(server, client, 10);
        var callbacks = Callbacks(client.NetMan);
        ProcessMessage original = null!;
        var dropped = 0;
        var maxBytes = 0;
        var markerUpdates = 0;
        var active = true;
        var resync = false;
        var explicitDeferredTransform = false;
        NetEntity markerNet = default;
        await server.WaitPost(() => markerNet = server.EntMan.GetNetEntity(marker));
        try
        {
            await client.WaitPost(() =>
            {
                original = callbacks[typeof(MsgState)];
                callbacks[typeof(MsgState)] = message =>
                {
                    var state = ((MsgState) message).State;
                    if (resync && state.EntityStates.Value.Any(s => s.NetEntity == net[8]
                        && s.ComponentChanges.Value.Any(c => c.State is TransformComponentState)))
                        explicitDeferredTransform = true;
                    maxBytes = Math.Max(maxBytes, state.PayloadSize);
                    if (active && dropped < 2 && state.EntityStates.Value.Any(s => net.Contains(s.NetEntity)))
                    {
                        dropped++;
                        return;
                    }
                    if (state.EntityStates.Value.Any(s => s.NetEntity == markerNet))
                        markerUpdates++;
                    original(message);
                };
            });
            await server.WaitPost(() =>
            {
                var random = new Random(932815);
                descriptions = Enumerable.Range(0, 9).Select(_ =>
                {
                    var bytes = new byte[49152];
                    random.NextBytes(bytes);
                    return Convert.ToBase64String(bytes);
                }).ToArray();
                targets = descriptions.Select((text, i) =>
                {
                    var uid = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                    server.System<MetaDataSystem>().SetEntityName(uid, $"entry-{i}");
                    server.System<MetaDataSystem>().SetEntityDescription(uid, text);
                    return uid;
                }).ToArray();
                net = targets.Select(uid => server.EntMan.GetNetEntity(uid)).ToArray();
            });
            await RunTicksSync(server, client, 3);
            await server.WaitPost(() =>
            {
                server.EntMan.DeleteEntity(targets[6]);
                descriptions[8] += "#changed-while-deferred";
                server.System<MetaDataSystem>().SetEntityDescription(targets[8], descriptions[8]);
                server.System<SharedTransformSystem>().SetCoordinates(targets[8], new EntityCoordinates(targets[7], new Vector2(3, 4)));
            });
            for (var i = 0; i < 480; i++)
            {
                var generation = i;
                await server.WaitPost(() => server.System<MetaDataSystem>().SetEntityName(marker, $"marker-{generation}"));
                await RunTicksSync(server, client, 1);
            }
            active = false;
            await CheckClient();
            Assert.That(dropped, Is.EqualTo(2));
            Assert.That(markerUpdates, Is.GreaterThan(50));
            Assert.That(maxBytes, Is.LessThan(80 * 1024), "Do not send all large creations as one fragmented snapshot.");

            // A full resynchronization resets per-entity ACKs, then must deliver every deferred entity again.
            // Prototype/default component data has zero dirty ticks and is omitted from ordinary initial states.
            await server.WaitPost(() => ((IComponent) server.EntMan.GetComponent<TransformComponent>(targets[8])).ClearTicks());
            await client.WaitPost(() => client.System<SharedTransformSystem>().SetCoordinates(
                client.EntMan.GetEntity(net[8]), new EntityCoordinates(client.EntMan.GetEntity(net[7]), new Vector2(77, 88))));
            resync = true;
            await client.WaitPost(() => client.ResolveDependency<IClientGameStateManager>().RequestFullState());
            await RunTicksSync(server, client, 100);
            Assert.That(explicitDeferredTransform, Is.True, "A deferred full-resync entry must include unchanged component states too.");
            await CheckClient();

            // Exercise ordinary PVS leave/re-entry with changes made while entities are hidden.
            await server.WaitPost(() => server.System<SharedTransformSystem>().SetCoordinates(player, new EntityCoordinates(map, new Vector2(300, 0))));
            await RunTicksSync(server, client, 15);
            await server.WaitPost(() =>
            {
                foreach (var i in Enumerable.Range(0, targets.Length).Where(i => i != 6))
                {
                    descriptions[i] += "#hidden-change";
                    server.System<MetaDataSystem>().SetEntityDescription(targets[i], descriptions[i]);
                }
                server.System<SharedTransformSystem>().SetCoordinates(player, new EntityCoordinates(map, Vector2.Zero));
            });
            await RunTicksSync(server, client, 100);
            await CheckClient();
            TestContext.Out.WriteLine($"async={asyncPvs} max_state_bytes={maxBytes} lost_states={dropped} marker_updates={markerUpdates}; deferred update, deletion, parent, full resync and re-entry verified.");
        }
        finally
        {
            await client.WaitPost(() => { if (original != null) callbacks[typeof(MsgState)] = original; });
        }

        async Task CheckClient()
        {
            await client.WaitAssertion(() =>
            {
                foreach (var i in Enumerable.Range(0, net.Length).Where(i => i != 6))
                {
                    var uid = client.EntMan.GetEntity(net[i]);
                    Assert.That(client.EntMan.GetComponent<MetaDataComponent>(uid).EntityDescription, Is.EqualTo(descriptions[i]));
                }
                Assert.That(client.EntMan.TryGetEntity(net[6], out var deleted) && client.EntMan.EntityExists(deleted), Is.False);
                var child = client.EntMan.GetComponent<TransformComponent>(client.EntMan.GetEntity(net[8]));
                Assert.That(child.ParentUid, Is.EqualTo(client.EntMan.GetEntity(net[7])));
                Assert.That(child.LocalPosition, Is.EqualTo(new Vector2(3, 4)));
            });
        }
    }

    private static Dictionary<Type, ProcessMessage> Callbacks(INetManager network) =>
        (Dictionary<Type, ProcessMessage>) network.GetType().GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(network)!;
}
