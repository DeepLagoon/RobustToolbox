using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Client.Timing;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsExplicitResetRetryTest : RobustIntegrationTest
{
    private sealed class TickEvent : EntityEventArgs;

    [TestCase(false)]
    [TestCase(true)]
    public async Task ResetDuringCooldownRecoversWhileDeltaAcksContinue(bool asynchronous)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid observer = default;
        EntityCoordinates destination = default;
        NetEntity marker = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asynchronous);
            var map = server.System<SharedMapSystem>().CreateMap();
            observer = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            destination = new EntityCoordinates(map, new Vector2(220, 220));
            marker = server.EntMan.GetNetEntity(server.EntMan.SpawnAttachedTo(null, destination));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, observer);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 16);
        var state = client.ResolveDependency<IClientGameStateManager>();
        var timing = client.ResolveDependency<IClientGameTiming>();
        await client.WaitPost(() =>
        {
            // Both requests precede the same send. One full state must satisfy them.
            state.RequestFullState();
            state.RequestFullState();
        });
        await RunTicksSync(server, client, 12);
        PvsSession data = null!;
        GameTick firstFull = default;
        await server.WaitAssertion(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            data = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
            firstFull = data.FullResyncTick;
            Assert.That(firstFull, Is.GreaterThan(GameTick.Zero));
            Assert.That(data.RequestedFull, Is.False);
            Assert.That(data.DeferredFullRequest, Is.Null);
            // Integration ticks do not advance the wall clock. Control the deadline explicitly.
            data.FullStateRequestCooldownEnd = server.Timing.RealTime + TimeSpan.FromMinutes(1);
            server.System<SharedTransformSystem>().SetCoordinates(observer, destination);
        });
        var lastApplied = timing.LastRealTick;
        var delivered = 0;
        await client.WaitPost(() =>
        {
            state.RequestFullState();
            state.RequestFullState();
            client.ResolveDependency<IEntityNetworkManager>().ReceivedSystemMessage += (_, message) =>
            {
                if (message is TickEvent)
                    delivered++;
            };
            // A ticked event arrives over the ordered channel even while the world is frozen.
            Callbacks(client.NetMan)[typeof(MsgEntity)](new MsgEntity
            {
                Type = EntityMessageType.SystemMessage,
                SystemMessage = new TickEvent(),
                SourceTick = lastApplied + 2,
            });
        });
        await RunTicksSync(server, client, 10);
        await client.WaitAssertion(() =>
        {
            Assert.That(timing.LastRealTick, Is.EqualTo(lastApplied));
            Assert.That(delivered, Is.Zero);
        });
        await server.WaitAssertion(() =>
        {
            Assert.That(data.LastReceivedAck, Is.GreaterThan(lastApplied));
            Assert.That(data.FullResyncTick, Is.EqualTo(firstFull), "Preserve the rate limit.");
            Assert.That(data.DeferredFullRequest, Is.Not.Null);
            data.FullStateRequestCooldownEnd = server.Timing.RealTime;
        });
        await RunTicksSync(server, client, server.Timing.TickRate * 6);
        await server.WaitAssertion(() =>
        {
            TestContext.Out.WriteLine($"ack={data.LastReceivedAck}, first={firstFull}, latest={data.FullResyncTick}");
            Assert.That(data.DeferredFullRequest, Is.Null);
            Assert.That(data.FullResyncTick, Is.GreaterThan(firstFull));
            Assert.That(data.LastReceivedAck, Is.GreaterThan(lastApplied + 5u * server.Timing.TickRate));
        });
        await client.WaitAssertion(() =>
        {
            TestContext.Out.WriteLine($"applied={lastApplied}->{timing.LastRealTick}, events={delivered}");
            Assert.That(timing.LastRealTick, Is.GreaterThan(lastApplied + 5u * server.Timing.TickRate));
            Assert.That(delivered, Is.EqualTo(1));
            Assert.That(client.EntMan.TryGetEntity(marker, out var uid), Is.True);
            Assert.That(client.MetaData(uid!.Value).Flags.HasFlag(MetaDataFlags.Detached), Is.False);
        });
    }

    [TestCase(false, false, 1)]
    [TestCase(true, false, 1)]
    [TestCase(false, true, 1)]
    [TestCase(true, true, 1)]
    [TestCase(false, true, 2)]
    [TestCase(true, true, 2)]
    public async Task LostExplicitResetRetriesFromZeroUntilClientAcknowledgesFullState(
        bool asynchronous, bool dropAckOnly, int losses)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);

        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asynchronous);
            var map = server.System<SharedMapSystem>().CreateMap();
            var viewer = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, viewer);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 16);

        var serverCallbacks = Callbacks(server.NetMan);
        var clientCallbacks = Callbacks(client.NetMan);
        var sent = new List<(GameTick From, GameTick To)>();
        ProcessMessage? originalRequest = null;
        ProcessMessage? originalState = null;
        ProcessMessage? originalAck = null;
        var lostAcks = 0;
        PvsSession data = null!;
        var previousAck = GameTick.Zero;
        var requests = 0;
        try
        {
            await server.WaitPost(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                data = pvs.PlayerData[server.PlayerMan.Sessions.Single()];
                previousAck = data.LastReceivedAck;
                Assert.That(previousAck, Is.GreaterThan(GameTick.Zero));
                Assert.That(previousAck, Is.GreaterThanOrEqualTo(data.PendingSnapshotTick));

                var handler = serverCallbacks[typeof(MsgStateRequestFull)];
                originalRequest = handler;
                var ackHandler = serverCallbacks[typeof(MsgStateAck)];
                originalAck = ackHandler;
                serverCallbacks[typeof(MsgStateAck)] = message =>
                {
                    if (dropAckOnly && requests > 0 && ((MsgStateAck) message).Sequence >= data.FullResyncTick && lostAcks < losses)
                    {
                        lostAcks++;
                        return;
                    }
                    ackHandler(message);
                };
                serverCallbacks[typeof(MsgStateRequestFull)] = message =>
                {
                    // Exercise the server retry independently of the client's wall-clock retry.
                    if (requests++ == 0)
                    {
                        previousAck = data.LastReceivedAck;
                        handler(message);
                    }
                };
            });
            await client.WaitPost(() =>
            {
                var handler = clientCallbacks[typeof(MsgState)];
                originalState = handler;
                clientCallbacks[typeof(MsgState)] = message =>
                {
                    var state = ((MsgState) message).State;
                    if (sent.Count == 0 && state.FromSequence != GameTick.Zero)
                        return;

                    sent.Add((state.FromSequence, state.ToSequence));
                    // Either the full state is not dispatched or its game-state ACK is lost.
                    if (dropAckOnly || sent.Count > 1)
                        handler(message);
                };
                client.ResolveDependency<IClientGameStateManager>().RequestFullState();
            });

            await RunTicksSync(server, client, 8);
            await client.WaitAssertion(() =>
            {
                Assert.That(sent, Has.Count.EqualTo(1));
                Assert.That(sent[0].From, Is.EqualTo(GameTick.Zero));
            });

            var ticksBeforeRetry = 0;
            await server.WaitPost(() =>
            {
                server.System<PvsSystem>().ProcessDisconnections();
                Assert.That(requests, Is.GreaterThanOrEqualTo(1));
                Assert.That(lostAcks, Is.EqualTo(dropAckOnly ? 1 : 0));
                Assert.That(data.LastReceivedAck, Is.EqualTo(previousAck));
                Assert.That(data.PendingSnapshotTick, Is.GreaterThan(previousAck));
                var retry = data.EarlySnapshotRetryTick ?? data.SnapshotRetryTick;
                ticksBeforeRetry = (int) (retry.Value - server.Timing.CurTick.Value) - 2;
                Assert.That(ticksBeforeRetry, Is.Positive);
            });
            await RunTicksSync(server, client, ticksBeforeRetry);
            await client.WaitAssertion(() => Assert.That(sent, Has.Count.EqualTo(1)));
            await server.WaitAssertion(() => Assert.That(data.LastReceivedAck, Is.EqualTo(previousAck)));

            await RunTicksSync(server, client, 12);
            var rate = server.Timing.TickRate;
            if (losses == 2)
            {
                await server.WaitAssertion(() =>
                {
                    Assert.That(lostAcks, Is.EqualTo(2));
                    Assert.That(data.EarlySnapshotRetryTick, Is.Null);
                    Assert.That(data.LastReceivedAck, Is.EqualTo(previousAck));
                });
                await RunTicksSync(server, client, 5 * rate);
            }

            var retriedFullTick = GameTick.Zero;
            await client.WaitAssertion(() =>
            {
                Assert.That(sent, Has.Count.GreaterThanOrEqualTo(losses + 2));
                Assert.That(sent.Take(losses + 1).Select(state => state.From), Is.All.EqualTo(GameTick.Zero));
                Assert.That(sent[1].To, Is.GreaterThan(sent[0].To));
                retriedFullTick = sent[losses].To;
                var elapsed = (sent[1].To.Value - sent[0].To.Value) / (double) rate;
                TestContext.Out.WriteLine($"First full retry after {elapsed:F2} seconds, lostAck={dropAckOnly}");
                Assert.That(elapsed, Is.EqualTo(1), "A drained, low-latency channel gets one early retry.");
                if (losses == 2)
                    Assert.That(sent[2].To.Value - sent[1].To.Value, Is.EqualTo(5 * rate));
                Assert.That(sent.Skip(losses + 1).Select(state => state.From),
                    Is.All.GreaterThanOrEqualTo(retriedFullTick),
                    "Once the retry is accepted, normal deltas must use the acknowledged full baseline.");
            });
            await server.WaitAssertion(() => Assert.That(data.LastReceivedAck, Is.GreaterThanOrEqualTo(retriedFullTick)));
        }
        finally
        {
            if (originalAck != null)
                await server.WaitPost(() => serverCallbacks[typeof(MsgStateAck)] = originalAck);
            if (originalRequest != null)
                await server.WaitPost(() => serverCallbacks[typeof(MsgStateRequestFull)] = originalRequest);
            if (originalState != null)
                await client.WaitPost(() => clientCallbacks[typeof(MsgState)] = originalState);
        }
    }

    private static Dictionary<Type, ProcessMessage> Callbacks(INetManager network)
        => (Dictionary<Type, ProcessMessage>) network.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(network)!;
}
