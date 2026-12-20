using System.Numerics;
using System.Reflection;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsMovingGridTests : RobustIntegrationTest
{
    [Test]
    public Task RemoteMovingGridsReuseOnlyEquivalentStates() => CheckGrids(8, 2, 1);

    [Test, Explicit("Manual Release profile of globally replicated grid roots.")]
    public Task MovingGridLoadProfile() => CheckGrids(96, 128, 80);

    private async Task CheckGrids(int viewers, int grids, int frames)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(viewers);
        var roots = new EntityUid[grids];
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(PvsCommonStateCVars.Enabled, true);
            var maps = server.System<SharedMapSystem>();
            var map = maps.CreateMap();
            foreach (var session in sessions)
            {
                var eye = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                server.PlayerMan.SetAttachedEntity(session, eye);
                server.PlayerMan.JoinGame(session);
            }
            for (var i = 0; i < grids; i++)
            {
                var grid = maps.CreateGridEntity(map);
                maps.SetTile(grid, Vector2i.Zero, new Tile(1));
                server.System<SharedTransformSystem>().SetLocalPosition(grid, new Vector2(1000 + 100 * i, 0));
                roots[i] = grid;
            }
        });
        await server.WaitRunTicks(20);
        await server.WaitAssertion(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            pvs.CacheSessionData(sessions);
            var em = server.EntMan;
            var tick = server.ResolveDependency<IGameTiming>().CurTick;
            var metadata = roots.Select(uid => em.GetComponent<MetaDataComponent>(uid)).ToArray();
            for (var i = 0; i < viewers; i++)
                pvs.PlayerData[sessions[i]].LastReceivedAck = tick - (uint)(i % 4 + 1);
            for (var i = 0; i < grids; i++)
            {
                server.System<SharedTransformSystem>().SetLocalPosition(roots[i], new Vector2(1000 + 100 * i, 3));
                em.DirtyField(roots[i], em.GetComponent<PhysicsComponent>(roots[i]), nameof(PhysicsComponent.LinearVelocity));
            }
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var prepare = typeof(PvsSystem).GetMethod("BeforeSerializeStates", flags)!.CreateDelegate<Action>(pvs);
            var release = typeof(PvsSystem).GetMethod("ReturnEntityState", flags)!.CreateDelegate<Action<EntityState>>(pvs);
            var get = typeof(PvsSystem).GetMethod("GetEntityState", flags)!
                .CreateDelegate<Func<ICommonSession?, EntityUid, GameTick, MetaDataComponent, PvsSession?, EntityState>>(pvs);
            var serializer = server.ResolveDependency<IRobustSerializer>();
            EntityState State(int i, int j) => get(sessions[i], roots[j], tick - (uint)(i % 4 + 1), metadata[j], null);
            byte[] Bytes(EntityState state)
            {
                using var stream = new MemoryStream();
                serializer.SerializeDirect(stream, state);
                return stream.ToArray();
            }

            // Force a burst of full grid states with and without the server batch.
            // Compare the wire result even for a recipient with no usable ACK.
            var maps = server.System<SharedMapSystem>();
            var tiles = new SharedMapSystem.TileSnapshotCache();
            (long Bytes, double Ms) FullBatch(bool share, int repeats)
            {
                var started = Stopwatch.GetTimestamp();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                for (var frame = 0; frame < repeats; frame++)
                {
                    maps.PvsTileSnapshots = share ? tiles : null;
                    try
                    {
                        for (var i = 0; i < viewers; i++)
                        for (var j = 0; j < grids; j++)
                            release(get(sessions[i], roots[j], GameTick.Zero, metadata[j], null));
                    }
                    finally
                    {
                        maps.PvsTileSnapshots = null;
                        tiles.Clear();
                    }
                }
                return (GC.GetAllocatedBytesForCurrentThread() - allocated, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            FullBatch(false, 1);
            FullBatch(true, 1);
            if (frames > 1)
            {
                for (var pass = 0; pass < 8; pass++)
                {
                    var share = (pass & 3) is 1 or 2;
                    var result = FullBatch(share, 8);
                    TestContext.Out.WriteLine($"GRID_FULL pass={pass} cache={share} bytes={result.Bytes} ms={result.Ms:F3}");
                }
            }

            // This measures preparation and recipient state construction, excluding transport.
            (long Bytes, double Ms, double Pause, double MaxObservedPause) Measure(bool enabled)
            {
                server.CfgMan.SetCVar(PvsCandidateCacheCVars.Enabled, enabled);
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var pause = GC.GetTotalPauseDuration();
                var observed = pause;
                var maxPause = 0d;
                var start = Stopwatch.GetTimestamp();
                for (var frame = 0; frame < frames; frame++)
                {
                    prepare();
                    for (var i = 0; i < viewers; i++)
                    for (var j = 0; j < grids; j++)
                        release(State(i, j));
                    var total = GC.GetTotalPauseDuration();
                    if (total == observed)
                        continue;
                    var remaining = total - observed;
                    observed = total;
                    var longest = 0d;
                    foreach (var duration in GC.GetGCMemoryInfo().PauseDurations)
                    {
                        remaining -= duration;
                        longest = Math.Max(longest, duration.TotalMilliseconds);
                    }
                    if (remaining >= TimeSpan.Zero)
                        maxPause = Math.Max(maxPause, longest);
                }
                return (GC.GetAllocatedBytesForCurrentThread() - allocated, Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                    (observed - pause).TotalMilliseconds, maxPause);
            }
            Measure(false);
            Measure(true);
            var before = Measure(false);
            var expected = new byte[viewers][];
            for (var i = 0; i < viewers; i++)
            {
                var state = State(i, 0);
                expected[i] = Bytes(state);
                release(state);
            }
            var extra = new[] { GameTick.Zero, tick - 12u };
            var fallback = new byte[extra.Length][];
            for (var i = 0; i < extra.Length; i++)
            {
                var state = get(sessions[0], roots[0], extra[i], metadata[0], null);
                fallback[i] = Bytes(state);
                release(state);
            }
            maps.PvsTileSnapshots = tiles;
            try
            {
                foreach (var session in sessions)
                {
                    var full = get(session, roots[0], GameTick.Zero, metadata[0], null);
                    Assert.That(Bytes(full), Is.EqualTo(fallback[0]));
                    release(full);
                }
            }
            finally
            {
                maps.PvsTileSnapshots = null;
                tiles.Clear();
            }
            var after = Measure(true);
            for (var i = 0; i < extra.Length; i++)
            {
                var state = get(sessions[0], roots[0], extra[i], metadata[0], null);
                Assert.That(Bytes(state), Is.EqualTo(fallback[i]));
                release(state);
            }
            TestContext.Out.WriteLine($"GRID_PROFILE recipients={viewers} grids={grids} frames={frames} reference={before} cached={after}");
            TransformComponentDeltaState? first = null;
            for (var i = 0; i < viewers; i++)
            {
                var state = State(i, 0);
                try
                {
                    Assert.That(Bytes(state), Is.EqualTo(expected[i]));
                    var transform = state.ComponentChanges.Value.Select(c => c.State).OfType<TransformComponentDeltaState>().Single();
                    first ??= transform;
                    Assert.That(transform, Is.SameAs(first));
                }
                finally
                {
                    release(state);
                }
            }
            if (frames > 1)
            {
                Assert.That(after.Bytes, Is.LessThan(before.Bytes));
                for (var pass = 0; pass < 8; pass++)
                {
                    var enabled = (pass & 3) is 1 or 2;
                    var result = Measure(enabled);
                    TestContext.Out.WriteLine($"GRID_PASS pass={pass} cache={enabled} bytes={result.Bytes} ms={result.Ms:F3} pause={result.Pause:F3} max_observed={result.MaxObservedPause:F3} rss={Environment.WorkingSet}");
                }
            }
        });
    }
}
