using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture, NonParallelizable]
public sealed class PvsFullHistoryTest : RobustIntegrationTest
{
    [Test]
    public void OnlyAdmittedFullRetriesCanAdvanceTheRetentionFloor()
    {
        var first = new GameTick(495000);
        var data = new PvsSession(Mock.Of<ICommonSession>(), null!)
        {
            PendingSnapshotTick = first,
        };
        data.TrackFullHistory(30);
        data.SnapshotRetryTick = first + 100000;
        data.TrackFullHistory(30);
        Assert.That(data.FullHistoryFloor, Is.EqualTo(GameTick.Zero));

        data.PendingSnapshotTick = first + 3599;
        data.TrackFullHistory(30);
        Assert.That(data.FullHistoryFloor, Is.EqualTo(GameTick.Zero));

        data.PendingSnapshotTick = first + 3600;
        data.TrackFullHistory(30);
        Assert.That(data.FullHistoryFloor, Is.EqualTo(first));
        data.PendingSnapshotTick = first + 3750;
        data.TrackFullHistory(30);
        Assert.That(data.FullHistoryFloor, Is.EqualTo(first + 150));
        Assert.That(data.LastReceivedAck, Is.EqualTo(GameTick.Zero));
        Assert.That(data.RetainHistorySince(first + 500), Is.EqualTo(first + 500));

        data.LastReceivedAck = first + 3500;
        data.TrackFullHistory(30);
        data.PendingSnapshotTick = first + 10000;
        data.TrackFullHistory(30);
        Assert.That(data.FullHistoryFloor, Is.EqualTo(GameTick.Zero), "Bulk deltas cannot discard history.");
        Assert.That(data.RetainHistorySince(data.LastReceivedAck), Is.EqualTo(data.LastReceivedAck));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task RepeatedFullSnapshotsRetireOnlyOldHistoryAndAcceptRecentAcks(bool explicitReset, bool previousSnapshot)
    {
        await using var pair = await StartConnectedPair(
            new() { Pool = false, CVarOverrides = { ["net.tickrate"] = "30" } },
            new() { Pool = false }, "history");
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var callbacks = (Dictionary<Type, ProcessMessage>) server.NetMan.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server.NetMan)!;
        var acknowledge = callbacks[typeof(MsgStateAck)];
        var delayed = new List<MsgStateAck>();
        var user = default(NetUserId);
        Entity<MapGridComponent> home = default;
        EntityUid actor = default, first = default, second = default;
        NetEntity player = default, gridId = default, oldId = default, recentId = default;
        PvsSession session = null!;
        PvsDeletionHistory history = null!;
        try
        {
            await server.WaitPost(() =>
            {
                server.CfgMan.SetCVar(CVars.NetPVS, true);
                server.CfgMan.SetCVar(CVars.NetPvsAsync, explicitReset);
                var maps = server.System<SharedMapSystem>();
                maps.CreateMap(out var mapId);
                home = maps.CreateGridEntity(mapId);
                for (var i = 0; i < 3; i++)
                    maps.SetTile(home, new Vector2i(i * 16, 0), new Tile(1));
                var pos = new EntityCoordinates(home.Owner, new Vector2(.5f, .5f));
                actor = server.EntMan.SpawnEntity(null, pos);
                first = server.EntMan.SpawnEntity(null, pos);
                second = server.EntMan.SpawnEntity(null, pos);
                player = server.EntMan.GetNetEntity(actor);
                oldId = server.EntMan.GetNetEntity(first);
                recentId = server.EntMan.GetNetEntity(second);
                gridId = server.EntMan.GetNetEntity(home.Owner);
                var peer = server.PlayerMan.Sessions.Single();
                user = peer.UserId;
                server.PlayerMan.SetAttachedEntity(peer, actor);
                if (!explicitReset)
                    callbacks[typeof(MsgStateAck)] = msg => delayed.Add((MsgStateAck) msg);
                server.PlayerMan.JoinGame(peer);
            });
            await RunTicksSync(server, client, 18);
            if (explicitReset)
            {
                await server.WaitPost(() =>
                    callbacks[typeof(MsgStateAck)] = msg => delayed.Add((MsgStateAck) msg));
                await client.WaitPost(() => client.ResolveDependency<IClientGameStateManager>().RequestFullState());
                await RunTicksSync(server, client, 10);
            }

            var previous = GameTick.Zero;
            await server.WaitPost(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                session = pvs.PlayerData.Values.Single();
                history = (PvsDeletionHistory) typeof(PvsSystem)
                    .GetField("_deletionHistory", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
                previous = session.LastReceivedAck;
                Assert.That(session.RequestedFull, Is.EqualTo(explicitReset));
                Assert.That(previous == GameTick.Zero, Is.EqualTo(!explicitReset));
                server.System<SharedMapSystem>().SetTile(home, new Vector2i(16, 0), Tile.Empty);
                server.EntMan.DeleteEntity(first);
            });
            await RunTicksSync(server, client, 3560);
            await server.WaitPost(() =>
            {
                Assert.That(session.FullHistoryFloor, Is.EqualTo(GameTick.Zero));
                server.System<MetaDataSystem>().SetEntityName(actor, "just-before-cutoff");
            });
            await RunTicksSync(server, client, 340);
            await server.WaitPost(() =>
            {
                server.System<PvsSystem>().ProcessDisconnections();
                Assert.That(delayed.Count, Is.GreaterThanOrEqualTo(26));
                var oldest = delayed.First(a => a.Sequence >= session.FullResyncTick);
                Assert.That(session.FullHistoryFloor, Is.GreaterThan(oldest.Sequence));
                Assert.That(session.LastReceivedAck, Is.EqualTo(previous));
                Assert.That(history.Count, Is.Zero);
                Assert.That(server.EntMan.GetComponent<MapGridComponent>(home.Owner).ChunkDeletionHistory, Is.Empty);

                acknowledge(oldest);
                Assert.That(session.LastReceivedAck, Is.EqualTo(previous));
                if (!previousSnapshot)
                    server.System<MetaDataSystem>().SetEntityName(actor, "after-retry");
                server.System<SharedMapSystem>().SetTile(home, new Vector2i(32, 0), Tile.Empty);
                server.EntMan.DeleteEntity(second);
            });

            await RunTicksSync(server, client, 5);
            await server.WaitPost(() =>
            {
                server.System<PvsSystem>().ProcessDisconnections();
                Assert.That(history.Count, Is.EqualTo(1));
                Assert.That(server.EntMan.GetComponent<MapGridComponent>(home.Owner).ChunkDeletionHistory, Has.Count.EqualTo(1));
                Assert.That(delayed[^1].Sequence, Is.EqualTo(session.PendingSnapshotTick));
                var accepted = previousSnapshot ? delayed[^2] : delayed[^1];
                Assert.That(accepted.Sequence, Is.GreaterThan(session.FullHistoryFloor));
                acknowledge(accepted);
                Assert.That(session.LastReceivedAck, Is.EqualTo(accepted.Sequence));
                callbacks[typeof(MsgStateAck)] = acknowledge;
            });
            await RunTicksSync(server, client, 3);
            await server.WaitAssertion(() =>
            {
                Assert.That(session.FullHistoryFloor, Is.EqualTo(GameTick.Zero));
                if (previousSnapshot)
                {
                    Assert.That(session.LastReceivedAck, Is.EqualTo(delayed[^2].Sequence));
                    Assert.That(session.PendingSnapshotTick, Is.GreaterThan(session.LastReceivedAck));
                    Assert.That(history.Count, Is.EqualTo(1));
                }
            });
            await RunTicksSync(server, client, 190);

            await client.WaitAssertion(() =>
            {
                var grid = client.EntMan.GetComponent<MapGridComponent>(client.EntMan.GetEntity(gridId));
                Assert.That(grid.ChunkCount, Is.EqualTo(1));
                Assert.That(client.EntMan.TryGetEntity(oldId, out var a) && client.EntMan.EntityExists(a), Is.False);
                Assert.That(client.EntMan.TryGetEntity(recentId, out var b) && client.EntMan.EntityExists(b), Is.False);
                var meta = client.EntMan.GetComponent<MetaDataComponent>(client.EntMan.GetEntity(player));
                Assert.That(meta.EntityName, Is.EqualTo(previousSnapshot ? "just-before-cutoff" : "after-retry"));
            });
            await server.WaitAssertion(() =>
            {
                Assert.That(session.RequestedFull, Is.False);
                Assert.That(session.LastReceivedAck, Is.GreaterThan(delayed[^1].Sequence));
                Assert.That(session.FromTick, Is.GreaterThan(delayed[^1].Sequence));
                Assert.That(history.Count, Is.Zero);
                Assert.That(server.EntMan.GetComponent<MapGridComponent>(home.Owner).ChunkDeletionHistory, Is.Empty);
            });
        }
        finally
        {
            await server.WaitPost(() => callbacks[typeof(MsgStateAck)] = acknowledge);
        }

        if (!explicitReset)
        {
            await client.WaitPost(() => client.ResolveDependency<IClientGameStateManager>().RequestFullState());
            await RunTicksSync(server, client, 22);
            await server.WaitAssertion(() =>
            {
                Assert.That(session.FullResyncTick, Is.GreaterThan(delayed[^1].Sequence));
                Assert.That(session.FullHistoryFloor, Is.EqualTo(GameTick.Zero));
                Assert.That(session.LastReceivedAck, Is.GreaterThan(session.FullResyncTick));
            });
        }

        await DisconnectClient(server, client);
        await ConnectClient(server, client, "history");
        await RunTicksSync(server, client, 10);
        await server.WaitPost(() =>
        {
            var next = server.PlayerMan.Sessions.Single();
            Assert.That(next.UserId, Is.EqualTo(user));
            server.PlayerMan.JoinGame(next);
        });
        await RunTicksSync(server, client, 16);
        await server.WaitAssertion(() =>
        {
            var next = server.System<PvsSystem>().PlayerData.Values.Single();
            Assert.That(next, Is.Not.SameAs(session));
            Assert.That(next.LastReceivedAck, Is.GreaterThan(GameTick.Zero));
            Assert.That(next.FullHistoryFloor, Is.EqualTo(GameTick.Zero));
        });
        await client.WaitAssertion(() =>
        {
            var grid = client.EntMan.GetComponent<MapGridComponent>(client.EntMan.GetEntity(gridId));
            Assert.That(grid.ChunkCount, Is.EqualTo(1));
        });
    }
}
