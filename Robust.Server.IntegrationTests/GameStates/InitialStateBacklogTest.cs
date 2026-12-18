using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class InitialStateBacklogTest : RobustIntegrationTest
{
    [Test, CancelAfter(600_000)]
    public async Task PacedPvsStatesKeepDeliveringNewEntitiesForAnHour()
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            map = server.System<SharedMapSystem>().CreateMap();
            var player = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 10);
        await client.WaitPost(() =>
        {
            client.CfgMan.SetCVar(CVars.NetPVSEntityBudget, 4);
            client.CfgMan.SetCVar(CVars.NetPVSEntityEnterBudget, 4);
        });
        await RunTicksSync(server, client, 10);

        INetChannel channel = null!;
        FieldInfo blocked = null!;
        GameTick started = default;
        var deferredTicks = 0;
        await server.WaitPost(() =>
        {
            channel = server.PlayerMan.Sessions.Single().Channel;
            blocked = channel.GetType().GetField("SimulateSendBackpressure")!;
            started = server.Timing.CurTick;
            deferredTicks = (int) Math.Ceiling(server.Timing.TickRate * 65 * 60 / 400.0);
        });
        EntityUid[] current = [];
        NetEntity[] targets = [];
        var retired = new List<NetEntity>();
        // Advance real simulation ticks, not just the clock, across 65 simulated minutes.
        // Each recovery must deliver new objects and deletions with the ordinary tiny budget.
        for (var cycle = 0; cycle < 400; cycle++)
        {
            if (cycle % 40 == 0)
            {
                await server.WaitPost(() =>
                {
                    retired.AddRange(targets);
                    foreach (var uid in current)
                        server.EntMan.DeleteEntity(uid);
                    current = Enumerable.Range(0, 12).Select(_ => server.EntMan.SpawnEntity(
                        null, new EntityCoordinates(map, Vector2.One))).ToArray();
                    targets = current.Select(uid => server.EntMan.GetNetEntity(uid)).ToArray();
                });
            }
            await server.WaitPost(() => blocked.SetValue(channel, true));
            await server.WaitRunTicks(deferredTicks);
            await client.WaitRunTicks(deferredTicks);
            GameTick recoveryTick = default;
            await server.WaitPost(() =>
            {
                recoveryTick = server.Timing.CurTick;
                blocked.SetValue(channel, false);
            });
            await RunTicksSync(server, client, 8);
            await client.WaitAssertion(() =>
            {
                foreach (var target in targets)
                    Assert.That(client.EntMan.TryGetEntity(target, out _), Is.True,
                        $"New entities must still arrive after congestion cycle {cycle}.");
                foreach (var target in retired)
                    Assert.That(client.EntMan.TryGetEntity(target, out var uid) && client.EntMan.EntityExists(uid), Is.False,
                        $"Deletion history must survive congestion cycle {cycle}.");
            });
            await server.WaitAssertion(() =>
                Assert.That(server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()].LastReceivedAck,
                    Is.GreaterThanOrEqualTo(recoveryTick), "Recovery must acknowledge a fresh state, without a growing backlog."));
        }
        await server.WaitAssertion(() =>
            Assert.That(server.Timing.CurTick.Value - started.Value, Is.GreaterThanOrEqualTo(server.Timing.TickRate * 65 * 60)));
    }

    [Test]
    public async Task PacedPvsStatesEventuallyDeliverMoreEntitiesThanEnterBudget()
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            map = server.System<SharedMapSystem>().CreateMap();
            var player = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 10);
        await client.WaitPost(() =>
        {
            client.CfgMan.SetCVar(CVars.NetPVSEntityBudget, 4);
            client.CfgMan.SetCVar(CVars.NetPVSEntityEnterBudget, 4);
        });
        await RunTicksSync(server, client, 10);
        INetChannel channel = null!;
        FieldInfo blocked = null!;
        NetEntity[] targets = [];
        await server.WaitPost(() =>
        {
            channel = server.PlayerMan.Sessions.Single().Channel;
            blocked = channel.GetType().GetField("SimulateSendBackpressure")!;
            blocked.SetValue(channel, true);
            targets = Enumerable.Range(0, 12).Select(_ => server.EntMan.GetNetEntity(
                server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.One)))).ToArray();
        });
        // Every delivered state is separated by deferred ticks. Previously, old visible
        // entities consumed the entry budget on each retry and permanently hid the rest.
        for (var i = 0; i < 16; i++)
        {
            await server.WaitPost(() => blocked.SetValue(channel, true));
            await RunTicksSync(server, client, 2);
            await server.WaitPost(() => blocked.SetValue(channel, false));
            await RunTicksSync(server, client, 1);
        }
        await client.WaitAssertion(() =>
        {
            foreach (var target in targets)
                Assert.That(client.EntMan.TryGetEntity(target, out _), Is.True,
                    "Deferred ticks must not repeatedly exhaust the budget on already visible entities.");
        });
    }

    [Test]
    public async Task CongestedTransportDefersOrdinaryStatesWithoutLosingCreationOrDeletion()
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        EntityUid map = default;
        EntityUid deleted = default;
        NetEntity deletedNet = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, false);
            map = server.System<SharedMapSystem>().CreateMap();
            deleted = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            deletedNet = server.EntMan.GetNetEntity(deleted);
            server.PlayerMan.JoinGame(server.PlayerMan.Sessions.Single());
        });
        await RunTicksSync(server, client, 10);
        await server.WaitRunTicks(1);
        var received = new List<GameTick>();
        await client.WaitPost(() =>
        {
            var field = client.NetMan.GetType().GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var callbacks = (Dictionary<Type, ProcessMessage>) field.GetValue(client.NetMan)!;
            var original = callbacks[typeof(MsgState)];
            callbacks[typeof(MsgState)] = message =>
            {
                received.Add(((MsgState) message).State.ToSequence);
                original(message);
            };
        });
        INetChannel channel = null!;
        FieldInfo blockedField = null!;
        GameTick blockedSince = default;
        EntityUid added = default;
        await server.WaitPost(() =>
        {
            channel = server.PlayerMan.Sessions.Single().Channel;
            blockedField = channel.GetType().GetField("SimulateSendBackpressure")!;
            blockedField.SetValue(channel, true);
            blockedSince = server.Timing.CurTick;
            added = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.One));
            server.EntMan.DeleteEntity(deleted);
        });
        await server.WaitRunTicks(10);
        await client.WaitRunTicks(1);
        await client.WaitAssertion(() =>
            Assert.That(received.Count(tick => tick >= blockedSince), Is.Zero,
                "An occupied reliable transport window must not accumulate ordinary state snapshots"));
        await server.WaitPost(() => blockedField.SetValue(channel, false));
        await RunTicksSync(server, client, 10);
        await client.WaitAssertion(() =>
        {
            Assert.That(client.EntMan.TryGetEntity(server.EntMan.GetNetEntity(added), out _), Is.True);
            Assert.That(client.EntMan.TryGetEntity(deletedNet, out var uid) && client.EntMan.EntityExists(uid), Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CreationBurstAfterLobbyAckOnlyPacesBulkSnapshots(bool bulk)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, false);
            map = server.System<SharedMapSystem>().CreateMap();
            server.PlayerMan.JoinGame(server.PlayerMan.Sessions.Single());
        });
        await RunTicksSync(server, client, 10);
        await server.WaitRunTicks(1); // Process the last small lobby ACK before pausing the client.

        GameTick lobbyAck = default;
        await server.WaitAssertion(() =>
        {
            lobbyAck = server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()].LastReceivedAck;
            Assert.That(lobbyAck, Is.GreaterThan(GameTick.Zero));
        });
        var received = new List<(Robust.Shared.GameStates.GameState State, int Bytes)>();
        await client.WaitPost(() =>
        {
            var field = client.NetMan.GetType().GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var callbacks = (Dictionary<Type, ProcessMessage>) field.GetValue(client.NetMan)!;
            var original = callbacks[typeof(MsgState)];
            callbacks[typeof(MsgState)] = message =>
            {
                var state = (MsgState) message;
                // Ignore small lobby deltas. The non-bulk fixture alone contains 2 KiB of random bytes.
                if (state.MsgSize > 1024)
                    received.Add((state.State, state.MsgSize));
                original(message);
            };
        });
        EntityUid added = default;
        await server.WaitPost(() =>
        {
            var random = new Random(20261104);
            for (var i = 0; i < (bulk ? 2000 : 1); i++)
            {
                added = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                var bytes = new byte[bulk ? 128 : 2048];
                random.NextBytes(bytes);
                server.System<MetaDataSystem>().SetEntityName(added, Convert.ToHexString(bytes));
            }
        });
        // Round/map creation can be a large delta even after the lobby was acknowledged.
        await server.WaitRunTicks(10);
        await server.WaitAssertion(() =>
            Assert.That(server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()].LastReceivedAck,
                Is.EqualTo(lobbyAck)));
        await client.WaitRunTicks(1);
        await client.WaitAssertion(() =>
        {
            Assert.That(received[0].State.FromSequence, Is.GreaterThan(GameTick.Zero));
            if (bulk)
                Assert.That(received[0].Bytes, Is.GreaterThan(64 * 1024));
            else
                Assert.That(received[0].Bytes, Is.LessThan(64 * 1024));
            Assert.That(received.Count, Is.EqualTo(bulk ? 1 : 10),
                "Acknowledging a small lobby state must not allow a heavy creation snapshot to flood the reliable queue");
        });
        await RunTicksSync(server, client, 10);
        await client.WaitAssertion(() =>
            Assert.That(client.EntMan.TryGetEntity(server.EntMan.GetNetEntity(added), out _), Is.True));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DelayedInitialAckDoesNotQueueAFullWorldEveryTick(bool waitForRetry)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        var received = new List<Robust.Shared.GameStates.GameState>();
        await client.WaitPost(() =>
        {
            var field = client.NetMan.GetType().GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var callbacks = (Dictionary<Type, ProcessMessage>) field.GetValue(client.NetMan)!;
            var original = callbacks[typeof(MsgState)];
            callbacks[typeof(MsgState)] = message =>
            {
                received.Add(((MsgState) message).State);
                if (waitForRetry && received.Count == 1)
                    return;
                original(message);
            };
        });

        EntityUid map = default;
        EntityUid deleted = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, false);
            map = server.System<SharedMapSystem>().CreateMap();
            var random = new Random(20261103);
            for (var i = 0; i < 150; i++)
            {
                var uid = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                if (i == 0)
                    deleted = uid;
                var bytes = new byte[64];
                random.NextBytes(bytes);
                server.System<MetaDataSystem>().SetEntityName(uid, Convert.ToHexString(bytes));
            }
            server.PlayerMan.JoinGame(server.PlayerMan.Sessions.Single());
        });

        // The client's network loop is paused, as during initial scene loading.
        var ticks = 10;
        if (waitForRetry)
            await server.WaitPost(() => ticks += 5 * server.ResolveDependency<IGameTiming>().TickRate);
        await server.WaitRunTicks(ticks);
        EntityUid added = default;
        NetEntity deletedNet = default;
        await server.WaitAssertion(() =>
        {
            var session = server.PlayerMan.Sessions.Single();
            Assert.That(server.System<PvsSystem>().PlayerData[session].LastReceivedAck, Is.EqualTo(GameTick.Zero),
                "Queueing reliable transport must never manufacture an acknowledgement");
            added = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.One));
            deletedNet = server.EntMan.GetNetEntity(deleted);
            server.EntMan.DeleteEntity(deleted);
        });
        await client.WaitRunTicks(1);
        await client.WaitAssertion(() =>
        {
            var full = received.Where(state => state.FromSequence == GameTick.Zero).ToArray();
            Assert.That(full.Length, Is.EqualTo(waitForRetry ? 2 : 1),
                "A slow initial receiver must not accumulate a full-world replay on every server tick");
            Assert.That(full[0].PayloadSize, Is.GreaterThan(1024));
        });
        await RunTicksSync(server, client, 10);
        await server.WaitAssertion(() =>
            Assert.That(server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()].LastReceivedAck,
                Is.GreaterThan(GameTick.Zero)));
        await client.WaitAssertion(() =>
        {
            Assert.That(client.EntMan.TryGetEntity(server.EntMan.GetNetEntity(added), out _), Is.True,
                "An entity created while the initial state was in flight must arrive after the real acknowledgement");
            Assert.That(client.EntMan.TryGetEntity(deletedNet, out var uid) && client.EntMan.EntityExists(uid), Is.False,
                "Deletion history must survive the ticks where initial-state serialization is deferred");
        });
    }
}
