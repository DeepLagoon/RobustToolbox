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

public sealed class PvsDelayedAckTest : RobustIntegrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task DeliveredStatesRecoverWhenTheirAcksStopArriving(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);

        EntityCoordinates near = default, far = default;
        EntityUid marker = default, moving = default;
        NetEntity markerNet = default, movingNet = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 60);
            var map = server.System<SharedMapSystem>().CreateMap();
            near = new EntityCoordinates(map, Vector2.One);
            far = new EntityCoordinates(map, new Vector2(200, 200));
            var viewer = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            marker = server.EntMan.SpawnAttachedTo(null, near);
            moving = server.EntMan.SpawnAttachedTo(null, near);
            markerNet = server.EntMan.GetNetEntity(marker);
            movingNet = server.EntMan.GetNetEntity(moving);
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, viewer);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 16);
        await client.WaitAssertion(() =>
        {
            var meta = client.MetaData(client.EntMan.GetEntity(movingNet));
            Assert.That(meta.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
        });

        var serverCallbacks = Callbacks(server.NetMan);
        var clientCallbacks = Callbacks(client.NetMan);
        ProcessMessage? originalAck = null, originalState = null;
        var frozenAck = GameTick.Zero;
        var originalSnapshot = GameTick.Zero;
        var withheldAcks = 0;
        var delivered = new List<GameTick>();
        try
        {
            await server.WaitPost(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                frozenAck = session.LastReceivedAck;
                originalSnapshot = session.PendingSnapshotTick;
                Assert.That(frozenAck, Is.GreaterThan(GameTick.Zero));
                Assert.That(frozenAck, Is.GreaterThanOrEqualTo(originalSnapshot));
                originalAck = serverCallbacks[typeof(MsgStateAck)];
                serverCallbacks[typeof(MsgStateAck)] = _ => withheldAcks++;
            });
            await client.WaitPost(() =>
            {
                var handler = clientCallbacks[typeof(MsgState)];
                originalState = handler;
                clientCallbacks[typeof(MsgState)] = message =>
                {
                    delivered.Add(((MsgState)message).State.ToSequence);
                    handler(message);
                };
            });

            await RunTicksSync(server, client, 70);
            await server.WaitPost(() =>
            {
                server.System<MetaDataSystem>().SetEntityName(marker, "Changed with ACKs withheld");
                server.System<SharedTransformSystem>().SetCoordinates(moving, far);
            });
            await RunTicksSync(server, client, 40);
            await client.WaitAssertion(() =>
            {
                Assert.That(client.MetaData(client.EntMan.GetEntity(markerNet)).EntityName,
                    Is.EqualTo("Changed with ACKs withheld"));
                Assert.That(client.MetaData(client.EntMan.GetEntity(movingNet)).Flags.HasFlag(MetaDataFlags.Detached),
                    Is.True);
            });

            await server.WaitPost(() =>
            {
                server.System<SharedTransformSystem>().SetCoordinates(moving, near);
                server.System<MetaDataSystem>().SetEntityName(moving, "Returned to view");
            });
            await RunTicksSync(server, client, 32);
            await client.WaitAssertion(() =>
            {
                var meta = client.MetaData(client.EntMan.GetEntity(movingNet));
                Assert.That(meta.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
                Assert.That(meta.EntityName, Is.EqualTo("Returned to view"));
            });

            GameTick resumeTick = default;
            uint retrySpacing = 0;
            await server.WaitPost(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(withheldAcks, Is.GreaterThan(60));
                Assert.That(session.LastReceivedAck, Is.EqualTo(frozenAck));
                Assert.That(session.PendingSnapshotTick, Is.EqualTo(originalSnapshot),
                    "This scenario must use ordinary recovery states and avoid bulk snapshot pacing.");
                retrySpacing = Math.Max(1u, ((uint) server.Timing.TickRate + 3) / 4);
                resumeTick = server.Timing.CurTick;
                serverCallbacks[typeof(MsgStateAck)] = originalAck!;
            });

            await RunTicksSync(server, client, 24);
            await server.WaitAssertion(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(session.LastReceivedAck, Is.GreaterThanOrEqualTo(resumeTick));
                Assert.That(session.LastReceivedAck, Is.GreaterThan(server.Timing.CurTick - 5));
            });
            await client.WaitAssertion(() =>
            {
                var recoveryTicks = delivered.Where(tick => tick > frozenAck + 60 && tick < resumeTick).ToArray();
                Assert.That(recoveryTicks.Length, Is.GreaterThan(1));
                Assert.That(recoveryTicks.Zip(recoveryTicks.Skip(1), (a, b) => b.Value - a.Value),
                    Is.All.GreaterThanOrEqualTo(retrySpacing), "Recovery packets must be spaced while ACKs are withheld.");
                var meta = client.MetaData(client.EntMan.GetEntity(movingNet));
                Assert.That(meta.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
                Assert.That(meta.EntityName, Is.EqualTo("Returned to view"));
            });
        }
        finally
        {
            if (originalAck != null)
                await server.WaitPost(() => serverCallbacks[typeof(MsgStateAck)] = originalAck);
            if (originalState != null)
                await client.WaitPost(() => clientCallbacks[typeof(MsgState)] = originalState);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task LateAckOutsideHistoryPreservesRoomAndResendsLostCreation(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var room = new List<NetEntity>();
        EntityCoordinates near = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            var map = server.System<SharedMapSystem>().CreateMap();
            near = new EntityCoordinates(map, Vector2.One);
            var viewer = server.EntMan.SpawnAttachedTo(null, near);
            for (var i = 0; i < 384; i++)
                room.Add(server.EntMan.GetNetEntity(server.EntMan.SpawnAttachedTo(null, near)));
            var player = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(player, viewer);
            server.PlayerMan.JoinGame(player);
        });
        await RunTicksSync(server, client, 25);
        var callbacks = Callbacks(server.NetMan);
        var clientCallbacks = Callbacks(client.NetMan);
        var acks = new List<MsgStateAck>();
        ProcessMessage? receive = null, receiveState = null;
        ProcessMessage? receiveLeave = null;
        var departed = new HashSet<NetEntity>();
        EntityUid entrant = default;
        NetEntity entrantNet = default;
        var lostStates = 0;
        GameTick late = default;
        try
        {
            await server.WaitPost(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(session.LastEnteringSent, Is.Zero);
                receive = callbacks[typeof(MsgStateAck)];
                callbacks[typeof(MsgStateAck)] = msg => acks.Add((MsgStateAck) msg);
            });

            await RunTicksSync(server, client, 10);
            await server.WaitPost(() =>
            {
                // Ordinary updates do not consume the 32 KiB creation budget.
                // Misclassifying these as entries would drop part of the room
                // and cause a real, reliable leave-PVS message to the client.
                var changedName = new string('X', 160);
                foreach (var net in room)
                    server.System<MetaDataSystem>().SetEntityName(server.EntMan.GetEntity(net), changedName);
                entrant = server.EntMan.SpawnAttachedTo(null, near);
                entrantNet = server.EntMan.GetNetEntity(entrant);
            });
            await client.WaitPost(() =>
            {
                var handler = clientCallbacks[typeof(MsgState)];
                receiveState = handler;
                var leave = clientCallbacks[typeof(MsgStateLeavePvs)];
                receiveLeave = leave;
                clientCallbacks[typeof(MsgStateLeavePvs)] = message =>
                {
                    var left = (MsgStateLeavePvs) message;
                    departed.UnionWith(left.Entities);
                    departed.UnionWith(left.ChunkEntities);
                    leave(message);
                };
                clientCallbacks[typeof(MsgState)] = message =>
                {
                    foreach (var state in ((MsgState) message).State.EntityStates.Span)
                    {
                        if (state.NetEntity != entrantNet)
                            continue;

                        lostStates++;
                        return;
                    }

                    handler(message);
                };
            });

            // The late ACK predates creation and outlives both its ring entry and the
            // single overflow entry. No packet carrying the new entity reaches the client yet.
            await RunTicksSync(server, client, PvsSystem.DirtyBufferSize + 5);
            await server.WaitPost(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(acks.Count, Is.GreaterThan(6));
                var msg = acks[6];
                late = msg.Sequence;
                Assert.That(session.Overflow.HasValue, Is.True);
                Assert.That(session.Overflow!.Value.Tick, Is.LessThan(late));
                Assert.That(session.PreviouslySent.TryGetValue(late, out _), Is.False);
                receive!(msg);
                Assert.That(session.LastReceivedAck, Is.EqualTo(late));
            });
            await RunTicksSync(server, client, 2);
            await client.WaitAssertion(() =>
            {
                var removed = room.Count(departed.Contains);
                TestContext.Out.WriteLine($"PVS_STATIONARY room={room.Count} removed={removed}");
                Assert.That(removed, Is.Zero, "A late ACK cannot move stationary entities out of view.");
            });
            await server.WaitAssertion(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                var index = server.EntMan.GetComponent<MetaDataComponent>(entrant).PvsData;
                Assert.That(session.LastReceivedAck, Is.EqualTo(late));
                Assert.That(session.DataMemory.Read(index.Index).EntityLastAcked, Is.EqualTo(GameTick.Zero));
                Assert.That(session.LastEnteringSent, Is.EqualTo(1),
                    "Only the new entity should continue entering after the expired ACK.");
                var sent = session.PreviouslySent[session.LastSerializedTick];
                Assert.That(sent, Does.Contain(index));
                Assert.That(sent.Count, Is.GreaterThanOrEqualTo(room.Count + 1));
            });
            await client.WaitAssertion(() =>
            {
                Assert.That(lostStates, Is.GreaterThan(1));
                Assert.That(client.EntMan.TryGetEntity(entrantNet, out _), Is.False);
            });
        }
        finally
        {
            if (receive != null)
                await server.WaitPost(() => callbacks[typeof(MsgStateAck)] = receive);
            if (receiveState != null)
                await client.WaitPost(() => clientCallbacks[typeof(MsgState)] = receiveState);
            if (receiveLeave != null)
                await client.WaitPost(() => clientCallbacks[typeof(MsgStateLeavePvs)] = receiveLeave);
        }
        await RunTicksSync(server, client, 10);
        await server.WaitAssertion(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var session = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
            var index = server.EntMan.GetComponent<MetaDataComponent>(entrant).PvsData;
            Assert.That(session.DataMemory.Read(index.Index).EntityLastAcked, Is.GreaterThan(late));
        });
        await client.WaitAssertion(() =>
        {
            Assert.That(client.MetaData(client.EntMan.GetEntity(entrantNet)).Flags.HasFlag(MetaDataFlags.Detached), Is.False);
            foreach (var net in room)
                Assert.That(client.MetaData(client.EntMan.GetEntity(net)).Flags.HasFlag(MetaDataFlags.Detached), Is.False);
        });
    }

    private static Dictionary<Type, ProcessMessage> Callbacks(INetManager network)
        => (Dictionary<Type, ProcessMessage>)network.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(network)!;
}
