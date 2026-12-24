using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using IClientGameStateManager = Robust.Client.GameStates.IClientGameStateManager;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture, NonParallelizable]
public sealed class PvsGridBudgetTest : RobustIntegrationTest
{
    [TestCase(1)]
    [TestCase(16)]
    [TestCase(128)]
    public void ContinuationEstimateMatchesMaterializedTiles(int size)
    {
        var fixtures = new HashSet<string> { "section-42", "обломок" };
        var datum = ChunkDatum.CreateModified(new Tile[size * size], fixtures, default);
        Assert.That(PvsSystem.GridChunkBytes((long) size * size, fixtures), Is.EqualTo(PvsSystem.GridChunkBytes(datum)));
        Assert.That(PvsSystem.GridChunkBytes(0, null), Is.EqualTo(PvsSystem.GridChunkBytes(ChunkDatum.Empty)));
    }

    [TestCase(3u, 12)]
    [TestCase(8u, 4)]
    public void HeavyStartupCountsConfirmedPagesAndRespectsServerLimit(uint delay, int tailMiB)
    {
        const int mib = 1024 * 1024;
        var page = new PvsGridTransfer();
        page.BeginPage(12 * mib, false, default, default, default, 30);
        Assert.That(page.ByteLimit, Is.EqualTo(12 * mib), "Light worlds use the configured limit.");
        page.BeginPage(12 * mib, true, default, default, default, 30);
        page.Paced = true;
        for (uint i = 1; i <= 5; i++)
        {
            var sent = new GameTick(100 * i);
            page.BeginPage(12 * mib, false, sent, sent - 1, sent + 50, 30);
            Assert.That(page.ByteLimit, Is.EqualTo(mib), "A missing ACK cannot advance the startup window.");
            page.BeginPage(12 * mib, false, sent, sent, sent + delay, 30);
            Assert.That(page.ByteLimit, Is.EqualTo(i == 5 ? tailMiB * mib : mib));
        }

        page.BeginPage(4096, false, default, default, default, 30);
        Assert.That(page.ByteLimit, Is.EqualTo(4096));
        page.Paced = false;
        page.BeginPage(12 * mib, false, default, default, default, 30);
        Assert.That(page.ByteLimit, Is.EqualTo(12 * mib), "Ordinary play must not inherit the startup cap.");
        page.BeginPage(12 * mib, true, default, default, default, 30);
        Assert.That(page.ByteLimit, Is.EqualTo(mib));
        page.Reset();
        page.BeginPage(12 * mib, false, default, default, default, 30);
        Assert.That(page.ByteLimit, Is.EqualTo(12 * mib));
    }

    [Test]
    public async Task HeavyViewerlessJoinPrioritizesNewViewerInsidePartialGrid()
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var pages = new List<(long Cost, bool LocalChunk, bool Actor)>();
        var last = new Vector2i(63, 63);
        var actor = EntityUid.Invalid;
        NetEntity home = default, viewer = default;
        var callbacks = (Dictionary<Type, ProcessMessage>) client.NetMan.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client.NetMan)!;
        var original = callbacks[typeof(MsgState)];
        await client.WaitPost(() => callbacks[typeof(MsgState)] = message =>
        {
            var states = ((MsgState) message).State.EntityStates.Value;
            foreach (var change in states.Where(s => s.NetEntity == home).SelectMany(s => s.ComponentChanges.Value))
            {
                var chunks = change.State switch
                {
                    MapGridComponentState full => full.FullGridData,
                    MapGridComponentDeltaState delta => delta.ChunkData,
                    _ => null
                };
                if (chunks is { Count: > 0 })
                    pages.Add((chunks.Values.Sum(c => PvsSystem.GridChunkBytes(c)), chunks.ContainsKey(last),
                        states.Any(s => s.NetEntity == viewer)));
            }
            original(message);
        });
        try
        {
            await server.WaitPost(() =>
            {
                server.CfgMan.SetCVar(CVars.NetPVS, true);
                server.CfgMan.SetCVar(CVars.GridSplitting, false);
                var maps = server.System<SharedMapSystem>();
                maps.CreateMap(out var id);
                var grid = maps.CreateGridEntity(id);
                var tiles = new List<(Vector2i, Tile)>();
                for (var y = 0; y < 64; y++)
                for (var x = 0; x < 64; x++)
                    tiles.Add((new Vector2i(x * 16, y * 16), new Tile(1)));
                maps.SetTiles(grid, tiles);
                home = server.EntMan.GetNetEntity(grid.Owner);
                actor = server.EntMan.SpawnAttachedTo(null,
                    new EntityCoordinates(grid.Owner, last * 16 + new Vector2(.5f, .5f)));
                viewer = server.EntMan.GetNetEntity(actor);
                server.PlayerMan.JoinGame(server.PlayerMan.Sessions.Single());
            });
            // The first page is already in flight when the lobby attaches the actor.
            await server.WaitRunTicks(2);
            await server.WaitPost(() => server.PlayerMan.SetAttachedEntity(server.PlayerMan.Sessions.Single(), actor));
            await RunTicksSync(server, client, 50);
            Assert.That(pages.Count, Is.GreaterThan(5));
            Assert.That(pages.Take(5).All(p => p.Cost <= 1024 * 1024), Is.True);
            Assert.That(pages[0].Actor, Is.False);
            Assert.That(pages[1].Actor, Is.True);
            Assert.That(pages[0].LocalChunk || pages[1].LocalChunk, Is.True,
                "The viewer should not have to wait behind thousands of distant chunks.");
            await client.WaitAssertion(() =>
            {
                var grid = client.EntMan.GetComponent<MapGridComponent>(client.EntMan.GetEntity(home));
                Assert.That(grid.ChunkCount, Is.EqualTo(4096));
                Assert.That(client.MetaData(client.EntMan.GetEntity(viewer)).Flags.HasFlag(MetaDataFlags.Detached), Is.False);
            });
        }
        finally
        {
            await client.WaitPost(() => callbacks[typeof(MsgState)] = original);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DelayedFirstPageAckAndLeaveIgnoreRetiredIndices(bool reuse)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid original = default, map = default;
        PvsIndex index = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 2);
            server.CfgMan.SetCVar(PvsUpdateCVars.GridBytes, 4096);
            var maps = server.System<SharedMapSystem>();
            map = maps.CreateMap(out var id);
            var grid = maps.CreateGridEntity(id);
            for (var i = 0; i < 4; i++)
                maps.SetTile(grid, new Vector2i(i * 16, 0), new Tile(1));
            original = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            index = server.EntMan.GetComponent<MetaDataComponent>(original).PvsData;
            server.System<PvsOverrideSystem>().AddForceSend(original);
            server.PlayerMan.JoinGame(server.PlayerMan.Sessions.Single());
        });
        // The client has not yet read its first page. Recycle the original
        // slot while the server is waiting for its real ACK.
        await server.WaitRunTicks(2);
        await server.WaitPost(() => server.EntMan.DeleteEntity(original));
        await server.WaitRunTicks(12);
        await server.WaitAssertion(() =>
        {
            if (reuse)
            {
                var replacement = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, new Vector2(1024, 0)));
                Assert.That(server.EntMan.GetComponent<MetaDataComponent>(replacement).PvsData, Is.EqualTo(index));
            }
            var data = server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()];
            Assert.That(data.PreviouslySent[data.PendingSnapshotTick], Does.Contain(index));
            Assert.That(data.LastReceivedAck, Is.EqualTo(GameTick.Zero));
        });
        await client.WaitRunTicks(2);
        await server.WaitRunTicks(2);
        await server.WaitAssertion(() =>
        {
            var data = server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()];
            Assert.That(data.LastReceivedAck, Is.GreaterThan(GameTick.Zero));
            var entry = data.DataMemory.Read(index.Index);
            Assert.That(entry.EntityLastAcked, Is.EqualTo(GameTick.Zero));
            Assert.That(entry.LastLeftView, Is.EqualTo(GameTick.Zero),
                "The old snapshot must not detach a deleted entity or the new occupant of its slot.");
        });
    }

    [Test]
    public async Task ServerStopsPagingHiddenAndDeletedGrids()
    {
        // Test scheduling independently of the client's generic detach path,
        // which does not support detaching a live broadphase root in Debug.
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var session = await server.AddDummySession();
        EntityUid grid = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            server.CfgMan.SetCVar(PvsUpdateCVars.GridBytes, 4096);
            var maps = server.System<SharedMapSystem>();
            maps.CreateMap(out var id);
            var ent = maps.CreateGridEntity(id);
            grid = ent.Owner;
            for (var i = 0; i < 12; i++)
                maps.SetTile(ent, new Vector2i(i * 16, 0), new Tile(1));
            server.PlayerMan.JoinGame(session);
        });
        await server.WaitRunTicks(3);
        PvsGridTransfer transfer = null!;
        await server.WaitAssertion(() =>
        {
            transfer = server.System<PvsSystem>().PlayerData[session].Grids;
            Assert.That(transfer.Streams.ContainsKey(grid), Is.True);
            server.System<PvsOverrideSystem>().RemoveForceSend(grid);
        });
        await server.WaitRunTicks(15);
        await server.WaitAssertion(() =>
        {
            Assert.That(transfer.Streams[grid].Remaining.Count, Is.GreaterThan(0));
            Assert.That(transfer.Paced, Is.False);
            Assert.That(transfer.ChunkCount, Is.Zero);
            server.System<PvsOverrideSystem>().AddForceSend(grid);
        });
        await server.WaitRunTicks(3);
        await server.WaitAssertion(() =>
        {
            Assert.That(transfer.ChunkCount, Is.Positive);
            server.EntMan.DeleteEntity(grid);
        });
        await server.WaitRunTicks(10);
        await server.WaitAssertion(() => Assert.That(transfer.Streams, Is.Empty));
    }

    [Test]
    public async Task ViewerlessReconnectRestartsAThousandGridTransfer()
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var ids = new List<NetEntity>();
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(PvsUpdateCVars.GridBytes, 256 * 1024);
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap(out var mapId);
            for (var i = 0; i < 1000; i++)
            {
                var grid = maps.CreateGridEntity(mapId);
                server.System<SharedTransformSystem>().SetCoordinates(grid.Owner,
                    new EntityCoordinates(map, new Vector2(i % 40 * 32, i / 40 * 32)));
                maps.SetTile(grid, Vector2i.Zero, new Tile(1));
                ids.Add(server.EntMan.GetNetEntity(grid.Owner));
            }
            server.PlayerMan.JoinGame(server.PlayerMan.Sessions.Single());
        });
        await RunTicksSync(server, client, 3);
        await server.WaitAssertion(() =>
        {
            var data = server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()];
            Assert.That(data.Viewers, Is.Empty);
            Assert.That(data.Grids.Deferred, Is.GreaterThan(0));
        });
        await DisconnectClient(server, client);
        await ConnectClient(server, client);
        await RunTicksSync(server, client, 10);
        await server.WaitPost(() => server.PlayerMan.JoinGame(server.PlayerMan.Sessions.Single()));
        await RunTicksSync(server, client, 120);
        await client.WaitAssertion(() =>
        {
            foreach (var id in ids)
            {
                var grid = client.EntMan.GetComponent<MapGridComponent>(client.EntMan.GetEntity(id));
                Assert.That(grid.ChunkCount, Is.EqualTo(1));
            }
        });
    }

    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task GridsReachClientAfterLossMutationAndFullReset(bool asyncPvs, bool culling)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        const int limit = 12 * 1024;
        const int remoteCount = 40;
        var ids = new List<NetEntity>();
        var entities = new List<EntityUid>();
        NetEntity player = default, near = default, local = default;
        Entity<MapGridComponent> home = default;
        var received = 0;
        var fullPages = 0;
        var lostResetAck = GameTick.Zero;
        var droppedAcks = 0;
        var lost = false;
        var dropDelta = true;
        var maxBytes = 0L;
        var callbacks = (Dictionary<Type, ProcessMessage>) client.NetMan.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client.NetMan)!;
        var serverCallbacks = (Dictionary<Type, ProcessMessage>) server.NetMan.GetType()
            .GetField("_callbacks", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server.NetMan)!;
        var ack = serverCallbacks[typeof(MsgStateAck)];
        await server.WaitPost(() => serverCallbacks[typeof(MsgStateAck)] = message =>
        {
            if (lostResetAck != GameTick.Zero && ((MsgStateAck) message).Sequence == lostResetAck)
            {
                droppedAcks++;
                return;
            }
            ack(message);
        });
        ProcessMessage original = null!;
        await client.WaitPost(() =>
        {
            original = callbacks[typeof(MsgState)];
            callbacks[typeof(MsgState)] = message =>
            {
                var state = ((MsgState) message).State;
                var states = state.EntityStates.Value;
                var chunks = states.SelectMany(s => s.ComponentChanges.Value)
                    .Select(c => c.State).SelectMany(s => s switch
                    {
                        MapGridComponentState full => full.FullGridData.Values.AsEnumerable(),
                        MapGridComponentDeltaState delta when delta.ChunkData != null => delta.ChunkData.Values,
                        _ => Enumerable.Empty<ChunkDatum>(),
                    }).ToList();
                if (chunks.Count > 0)
                {
                    received++;
                    maxBytes = Math.Max(maxBytes, chunks.Sum(c => PvsSystem.GridChunkBytes(c)));
                    if (state.FromSequence == GameTick.Zero)
                    {
                        fullPages++;
                        if (fullPages == 2)
                            lostResetAck = state.ToSequence;
                        var first = states.Single(s => s.NetEntity == near);
                        var grid = first.ComponentChanges.Value.Select(c => c.State).OfType<MapGridComponentState>().Single();
                        Assert.That(grid.FullGridData.ContainsKey(new Vector2i(16, 0)), Is.True);
                        Assert.That(states.Any(s => s.NetEntity == player), Is.True);
                        Assert.That(states.Any(s => s.NetEntity == local), Is.True);
                        if (culling)
                            Assert.That(states.Any(s => ids.Contains(s.NetEntity)), Is.False);
                    }
                    else if (dropDelta)
                    {
                        dropDelta = false;
                        lost = true;
                        return;
                    }
                }
                original(message);
            };
        });
        try
        {
            await server.WaitPost(() =>
            {
                server.CfgMan.SetCVar(CVars.NetPVS, culling);
                server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
                server.CfgMan.SetCVar(PvsUpdateCVars.GridBytes, limit);
                var maps = server.System<SharedMapSystem>();
                var map = maps.CreateMap(out var mapId);
                for (var i = 0; i < remoteCount; i++)
                {
                    var remote = maps.CreateGridEntity(mapId);
                    server.System<SharedTransformSystem>().SetCoordinates(remote.Owner,
                        new EntityCoordinates(map, new Vector2(1024 + i * 64, 0)));
                    maps.SetTile(remote, Vector2i.Zero, new Tile(1));
                    ids.Add(server.EntMan.GetNetEntity(remote.Owner));
                    entities.Add(remote.Owner);
                }
                // Deliberately create the viewer's grid last and its nearest chunk last.
                home = maps.CreateGridEntity(mapId);
                for (var i = 0; i <= 16; i++)
                    maps.SetTile(home, new Vector2i(i * 16, 0), new Tile(1));
                near = server.EntMan.GetNetEntity(home.Owner);
                var coordinates = new EntityCoordinates(home.Owner, new Vector2(256.5f, 0.5f));
                var actor = server.EntMan.SpawnEntity(null, coordinates);
                player = server.EntMan.GetNetEntity(actor);
                local = server.EntMan.GetNetEntity(server.EntMan.SpawnEntity(null, coordinates));
                var session = server.PlayerMan.Sessions.Single();
                server.PlayerMan.SetAttachedEntity(session, actor);
                server.PlayerMan.JoinGame(session);
            });
            await RunTicksSync(server, client, 18);
            Assert.That(lost, Is.True);
            Assert.That(received, Is.EqualTo(2), "No page may advance before a real client ACK.");
            await server.WaitPost(() =>
            {
                var maps = server.System<SharedMapSystem>();
                maps.SetTile(home, Vector2i.Zero, Tile.Empty);
                maps.SetTile(home, new Vector2i(1, 0), new Tile(1, 1));
                maps.SetTile(home, new Vector2i(32, 0), Tile.Empty);
                maps.SetTile(home, new Vector2i(256, 0), new Tile(1, 2));
                server.EntMan.DeleteEntity(entities[^1]);
            });
            await RunTicksSync(server, client, (int) server.Timing.TickRate * 5 + 160);
            await CheckTiles();
            Assert.That(received, Is.GreaterThan(10));
            await client.WaitPost(() => client.ResolveDependency<IClientGameStateManager>().RequestFullState());
            await RunTicksSync(server, client, 18);
            Assert.That(droppedAcks, Is.GreaterThan(0));
            Assert.That(fullPages, Is.EqualTo(2), "A dropped reset ACK must not immediately resend the full page.");
            await server.WaitAssertion(() =>
            {
                var data = server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(data.LastReceivedAck, Is.LessThan(lostResetAck));
            });
            await RunTicksSync(server, client, (int) server.Timing.TickRate * 5 + 160);
            await CheckTiles();
            Assert.That(fullPages, Is.EqualTo(3), "Expected an initial snapshot, an explicit reset and one retry.");
            Assert.That(maxBytes, Is.LessThanOrEqualTo(limit));
            await server.WaitAssertion(() =>
            {
                var data = server.System<PvsSystem>().PlayerData[server.PlayerMan.Sessions.Single()];
                Assert.That(data.Grids.Streams, Is.Empty);
                Assert.That(data.Grids.Deferred, Is.Zero);
            });
        }
        finally
        {
            await server.WaitPost(() => serverCallbacks[typeof(MsgStateAck)] = ack);
            await client.WaitPost(() => callbacks[typeof(MsgState)] = original);
        }

        async Task CheckTiles()
        {
            await client.WaitAssertion(() =>
            {
                var uid = client.EntMan.GetEntity(near);
                var grid = client.EntMan.GetComponent<MapGridComponent>(uid);
                var maps = client.System<SharedMapSystem>();
                Assert.That(grid.ChunkCount, Is.EqualTo(16));
                Assert.That(maps.GetTileRef(uid, grid, new Vector2i(1, 0)).Tile, Is.EqualTo(new Tile(1, 1)));
                Assert.That(maps.GetTileRef(uid, grid, new Vector2i(256, 0)).Tile, Is.EqualTo(new Tile(1, 2)));
                Assert.That(grid.HasChunk(new Vector2i(2, 0)), Is.False);
                foreach (var id in ids.SkipLast(1))
                    Assert.That(client.EntMan.GetComponent<MapGridComponent>(client.EntMan.GetEntity(id)).ChunkCount, Is.EqualTo(1));
                Assert.That(client.EntMan.TryGetEntity(ids[^1], out var deleted) && client.EntMan.EntityExists(deleted), Is.False);
            });
        }
    }
}
