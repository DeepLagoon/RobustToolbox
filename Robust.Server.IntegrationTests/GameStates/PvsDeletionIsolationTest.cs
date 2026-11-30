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
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture, NonParallelizable]
public sealed class PvsDeletionIsolationTest : RobustIntegrationTest
{
    [TestCase(false, 0)]
    [TestCase(true, 0)]
    [TestCase(true, 1)]
    [TestCase(true, 2)]
    [TestCase(true, 4)]
    public async Task StalledAckDoesNotDelayHealthyClientAndRecovers(bool asyncPvs, int parallelCount)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false }, "stalled");
        var stalled = pair.Client;
        var server = pair.Server;
        var healthy = StartClient(new() { Pool = false });
        await ConnectClient(server, healthy, "healthy");

        async Task Step(int ticks)
        {
            for (var i = 0; i < ticks; i++)
            {
                await server.WaitRunTicks(1);
                // A manual tick completes before the asynchronous sender. Drain it before
                // advancing receivers, without advancing simulation time or relaxing the lag checks.
                await server.WaitPost(() => server.System<PvsSystem>().ProcessDisconnections());
                await stalled.WaitRunTicks(1);
                await healthy.WaitRunTicks(1);
            }
        }

        await Step(10);
        ICommonSession stalledSession = null!, healthySession = null!;
        EntityUid map = default, marker = default;
        EntityUid[] retired = [];
        NetEntity[] retiredNet = [];
        NetEntity markerNet = default, createdNet = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetTickrate, 30);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            server.CfgMan.SetCVar(CVars.ThreadParallelCount, parallelCount);
            map = server.System<SharedMapSystem>().CreateMap();
            stalledSession = server.PlayerMan.Sessions.Single(x => x.Name == "stalled");
            healthySession = server.PlayerMan.Sessions.Single(x => x.Name == "healthy");
            foreach (var session in new[] { stalledSession, healthySession })
            {
                var player = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                server.PlayerMan.SetAttachedEntity(session, player);
                server.PlayerMan.JoinGame(session);
            }
            marker = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.One));
            markerNet = server.EntMan.GetNetEntity(marker);
            server.System<MetaDataSystem>().SetEntityName(marker, "marker-0");
            retired = Enumerable.Range(0, 128).Select(_ => server.EntMan.SpawnEntity(
                null, new EntityCoordinates(map, Vector2.One))).ToArray();
            retiredNet = retired.Select(uid => server.EntMan.GetNetEntity(uid)).ToArray();
        });
        await Step(20);

        async Task AssertRetired(ClientIntegrationInstance client, bool exists)
        {
            await client.WaitAssertion(() =>
            {
                foreach (var net in retiredNet)
                    Assert.That(client.EntMan.TryGetEntity(net, out var uid) && client.EntMan.EntityExists(uid),
                        Is.EqualTo(exists), $"Retired entity {net}");
            });
        }

        await AssertRetired(stalled, true);
        await AssertRetired(healthy, true);
        var baselineApplicationLag = 0;
        for (var generation = 1; generation <= 12; generation++)
        {
            var value = generation;
            await server.WaitPost(() =>
            {
                server.System<MetaDataSystem>().SetEntityName(marker, $"marker-{value}");
                server.System<SharedTransformSystem>().SetLocalPosition(marker, new Vector2(1 + value / 100f, 1));
            });
            await Step(1);
            await healthy.WaitPost(() =>
            {
                var name = healthy.EntMan.GetComponent<MetaDataComponent>(healthy.EntMan.GetEntity(markerNet)).EntityName;
                baselineApplicationLag = Math.Max(baselineApplicationLag, value - int.Parse(name["marker-".Length..]));
            });
        }
        await Step(5);
        var serverCallbacks = Callbacks(server.NetMan);
        var stalledCallbacks = Callbacks(stalled.NetMan);
        var healthyCallbacks = Callbacks(healthy.NetMan);
        ProcessMessage originalAck = null!, originalStalledState = null!, originalHealthyState = null!;
        var dropAck = true;
        var dropStalledStates = true;
        var droppedAcks = 0;
        var healthyPackets = new List<(uint Tick, NetEntity[] Deletions, int Bytes)>();
        GameTick frozenAck = default, deletedTick = default;
        var initialPackets = 0;
        uint latestTick = 0;
        var latestGeneration = 12;
        var maxApplicationLag = 0;
        try
        {
            await server.WaitPost(() =>
            {
                frozenAck = server.System<PvsSystem>().PlayerData[stalledSession].LastReceivedAck;
                originalAck = serverCallbacks[typeof(MsgStateAck)];
                serverCallbacks[typeof(MsgStateAck)] = message =>
                {
                    if (dropAck && message.MsgChannel.UserId == stalledSession.UserId)
                    {
                        droppedAcks++;
                        return;
                    }
                    originalAck(message);
                };
            });
            await stalled.WaitPost(() =>
            {
                originalStalledState = stalledCallbacks[typeof(MsgState)];
                stalledCallbacks[typeof(MsgState)] = message =>
                {
                    if (!dropStalledStates) originalStalledState(message);
                };
            });
            await healthy.WaitPost(() =>
            {
                originalHealthyState = healthyCallbacks[typeof(MsgState)];
                healthyCallbacks[typeof(MsgState)] = message =>
                {
                    var state = ((MsgState)message).State;
                    healthyPackets.Add((state.ToSequence.Value, state.EntityDeletions.Value.ToArray(), state.PayloadSize));
                    originalHealthyState(message);
                };
            });
            await server.WaitPost(() =>
            {
                deletedTick = server.Timing.CurTick;
                foreach (var entity in retired) server.EntMan.DeleteEntity(entity);
                createdNet = server.EntMan.GetNetEntity(server.EntMan.SpawnEntity(null,
                    new EntityCoordinates(map, Vector2.One)));
            });
            await Step(8);
            await AssertRetired(healthy, false);
            await AssertRetired(stalled, true);
            await server.WaitAssertion(() =>
            {
                var pvs = server.System<PvsSystem>();
                Assert.That(pvs.PlayerData[healthySession].LastReceivedAck, Is.GreaterThanOrEqualTo(deletedTick));
                Assert.That(pvs.PlayerData[stalledSession].LastReceivedAck, Is.EqualTo(frozenAck));
                Assert.That(HistoryCount(pvs), Is.GreaterThanOrEqualTo(retired.Length));
            });
            await healthy.WaitPost(() => initialPackets = healthyPackets.Count);

            // Cross the reliable-send ACK threshold, changing a real visible entity every tick.
            for (var generation = 13; generation <= 84; generation++)
            {
                var value = generation;
                await server.WaitPost(() =>
                {
                    latestTick = server.Timing.CurTick.Value;
                    latestGeneration = value;
                    server.System<MetaDataSystem>().SetEntityName(marker, $"marker-{value}");
                    server.System<SharedTransformSystem>().SetLocalPosition(marker, new Vector2(1 + value / 100f, 1));
                });
                await Step(1);
                await healthy.WaitAssertion(() =>
                {
                    Assert.That(healthyPackets.Count, Is.GreaterThan(initialPackets));
                    Assert.That((long)latestTick - healthyPackets[^1].Tick, Is.LessThanOrEqualTo(3L),
                        "The healthy receiver must continue to get fresh states during the other client's outage.");
                    var uid = healthy.EntMan.GetEntity(markerNet);
                    var receivedGeneration = int.Parse(healthy.EntMan.GetComponent<MetaDataComponent>(uid).EntityName["marker-".Length..]);
                    var lag = latestGeneration - receivedGeneration;
                    maxApplicationLag = Math.Max(maxApplicationLag, lag);
                    Assert.That(lag, Is.InRange(0, baselineApplicationLag + 1),
                        "Entity application must not develop a backlog beyond normal client buffering.");
                    Assert.That(healthy.EntMan.GetComponent<TransformComponent>(uid).LocalPosition.X,
                        Is.EqualTo(1 + latestGeneration / 100f).Within((baselineApplicationLag + 1) / 100f + .001f));
                });
            }
            await healthy.WaitAssertion(() =>
            {
                var packets = healthyPackets.Skip(initialPackets).ToArray();
                Assert.That(packets.Length, Is.GreaterThanOrEqualTo(69));
                Assert.That(packets.SelectMany(x => x.Deletions).Intersect(retiredNet), Is.Empty,
                    "The stalled client's retained deletions must not be serialized to the already-ACKed receiver.");
                var maxGap = packets.Zip(packets.Skip(1), (a, b) => b.Tick - a.Tick).Max();
                Assert.That(maxGap, Is.LessThanOrEqualTo(3u));
                TestContext.Out.WriteLine($"async={asyncPvs} healthy_packets={packets.Length} max_packet_gap_ticks={maxGap} baseline_application_lag_ticks={baselineApplicationLag} max_application_lag_ticks={maxApplicationLag} max_payload_bytes={packets.Max(x => x.Bytes)} stale_deletions_resent=0");
            });
            await server.WaitAssertion(() =>
                Assert.That(server.System<PvsSystem>().PlayerData[stalledSession].LastReceivedAck, Is.EqualTo(frozenAck)));

            // Restore reception first, but keep rejecting ACKs. The history must remain available.
            await stalled.WaitPost(() => dropStalledStates = false);
            await Step(10);
            await AssertRetired(stalled, false);
            await stalled.WaitAssertion(() =>
            {
                Assert.That(stalled.EntMan.TryGetEntity(createdNet, out _), Is.True);
                Assert.That(stalled.EntMan.GetComponent<MetaDataComponent>(stalled.EntMan.GetEntity(markerNet)).EntityName,
                    Is.EqualTo($"marker-{latestGeneration}"));
                Assert.That(stalled.EntMan.GetComponent<TransformComponent>(stalled.EntMan.GetEntity(markerNet)).LocalPosition,
                    Is.EqualTo(new Vector2(1 + latestGeneration / 100f, 1)));
            });
            await server.WaitAssertion(() =>
            {
                Assert.That(droppedAcks, Is.GreaterThan(0));
                Assert.That(server.System<PvsSystem>().PlayerData[stalledSession].LastReceivedAck, Is.EqualTo(frozenAck));
                Assert.That(HistoryCount(server.System<PvsSystem>()), Is.GreaterThanOrEqualTo(retired.Length));
            });

            GameTick recoveryTick = default;
            await server.WaitPost(() => { recoveryTick = server.Timing.CurTick; dropAck = false; });
            await Step(12);
            await server.WaitAssertion(() =>
            {
                var pvs = server.System<PvsSystem>();
                Assert.That(pvs.PlayerData[stalledSession].LastReceivedAck, Is.GreaterThanOrEqualTo(recoveryTick));
                Assert.That(pvs.PlayerData[healthySession].LastReceivedAck, Is.GreaterThanOrEqualTo(recoveryTick));
                Assert.That(HistoryCount(pvs), Is.Zero);
                TestContext.Out.WriteLine($"async={asyncPvs} frozen_ack={frozenAck} recovered_ack={pvs.PlayerData[stalledSession].LastReceivedAck} dropped_acks={droppedAcks} retained_deletions_after_recovery=0");
            });
            await AssertRetired(stalled, false);
            await AssertRetired(healthy, false);
        }
        finally
        {
            await server.WaitPost(() => { if (originalAck != null) serverCallbacks[typeof(MsgStateAck)] = originalAck; });
            await stalled.WaitPost(() => { if (originalStalledState != null) stalledCallbacks[typeof(MsgState)] = originalStalledState; });
            await healthy.WaitPost(() => { if (originalHealthyState != null) healthyCallbacks[typeof(MsgState)] = originalHealthyState; });
            await DisconnectClient(server, healthy);
        }
    }

    private static Dictionary<Type, ProcessMessage> Callbacks(INetManager network)
        => (Dictionary<Type, ProcessMessage>)network.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(network)!;

    private static int HistoryCount(PvsSystem pvs)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var history = typeof(PvsSystem).GetField("_deletionHistory", flags)?.GetValue(pvs);
        if (history != null) return (int)history.GetType().GetProperty("Count")!.GetValue(history)!;
        // Also permits a negative-control run against the unpatched engine.
        return ((System.Collections.ICollection)typeof(PvsSystem).GetField("_deletedEntities", flags)!.GetValue(pvs)!).Count;
    }
}
