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
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsExplicitResetRetryTest : RobustIntegrationTest
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task LostExplicitResetRetriesFromZeroUntilClientAcknowledgesFullState(bool asynchronous, bool dropAckOnly)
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
                    if (dropAckOnly && requests > 0 && ((MsgStateAck) message).Sequence >= data.FullResyncTick && lostAcks == 0)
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
                ticksBeforeRetry = (int) (data.SnapshotRetryTick.Value - server.Timing.CurTick.Value) - 2;
                Assert.That(ticksBeforeRetry, Is.Positive);
            });
            await RunTicksSync(server, client, ticksBeforeRetry);
            await client.WaitAssertion(() => Assert.That(sent, Has.Count.EqualTo(1)));
            await server.WaitAssertion(() => Assert.That(data.LastReceivedAck, Is.EqualTo(previousAck)));

            await RunTicksSync(server, client, 12);
            var retriedFullTick = GameTick.Zero;
            await client.WaitAssertion(() =>
            {
                Assert.That(sent, Has.Count.GreaterThanOrEqualTo(3));
                Assert.That(sent[1].From, Is.EqualTo(GameTick.Zero));
                Assert.That(sent[1].To, Is.GreaterThan(sent[0].To));
                retriedFullTick = sent[1].To;
                Assert.That(sent.Skip(2).Select(state => state.From),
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
