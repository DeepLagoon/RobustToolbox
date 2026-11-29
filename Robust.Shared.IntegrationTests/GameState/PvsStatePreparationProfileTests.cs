using Stopwatch = System.Diagnostics.Stopwatch;
using NetworkGameState = Robust.Shared.GameStates.GameState;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared.GameState;

/// <summary>Explicit synthetic component-state construction and native serialization profile, not a TPS test.</summary>
[TestFixture]
public sealed class PvsStatePreparationProfileTests : RobustIntegrationTest
{
    [TestCase(32, false)]
    [TestCase(256, false)]
    [TestCase(32, true)]
    [Explicit("Manual performance profile; run without other builds or benchmarks.")]
    public async Task PrepareAndSerializeRealEngineStates(int statesPerPacket, bool delta)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitRunTicks(1);
        var players = await server.AddDummySessions(64);
        await server.WaitPost(() =>
        {
            var entities = server.EntMan;
            var pvs = entities.System<PvsSystem>();
            var map = entities.System<SharedMapSystem>().CreateMap();
            // Dormant world data remains allocated; only the selected packet entities generate states.
            for (var i = 0; i < 100000; i++)
                entities.AddComponent<PhysicsComponent>(entities.SpawnEntity(null, new EntityCoordinates(map, new Vector2(10000, 10000))));
            var packets = new (EntityUid Uid, MetaDataComponent Meta)[players.Length][];
            for (var player = 0; player < packets.Length; player++)
            {
                packets[player] = new (EntityUid, MetaDataComponent)[statesPerPacket];
                for (var i = 0; i < statesPerPacket; i++)
                {
                    var uid = entities.SpawnEntity(null, new EntityCoordinates(map, new Vector2(player, i)));
                    entities.AddComponent<PhysicsComponent>(uid);
                    packets[player][i] = (uid, entities.GetComponent<MetaDataComponent>(uid));
                }
            }
            var fromTick = GameTick.Zero;
            if (delta)
            {
                server.Timing.CurTick += 2;
                fromTick = server.Timing.CurTick - 1;
                var transforms = entities.System<SharedTransformSystem>();
                foreach (var packet in packets)
                    foreach (var (uid, _) in packet)
                        transforms.SetLocalPosition(uid, new Vector2(.25f, .5f));
            }
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            pvs.SendGameStates(Array.Empty<ICommonSession>()); // Initialize native component event dispatch.
            pvs.CacheSessionData(players);
            var sessions = players.Select(player => pvs.PlayerData[player]).ToArray();
            var serializer = server.ResolveDependency<IRobustSerializer>();
            var pool = (PvsComponentChangePool) typeof(PvsSystem)
                .GetField("_componentChangeListPool", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pvs)!;
            var construct = typeof(PvsSystem).GetMethod("GetEntityState", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Func<ICommonSession?, EntityUid, GameTick, MetaDataComponent, PvsSession?, EntityState>>(pvs);
            var probe = construct(players[0], packets[0][0].Uid, fromTick, packets[0][0].Meta, null);
            Assert.That(probe.ComponentChanges.Value.Count(), Is.GreaterThanOrEqualTo(delta ? 1 : 2),
                "The profile must exercise real component states, not empty lists.");
            if (delta)
                Assert.That(probe.ComponentChanges.Value.Any(change => change.State is IComponentDeltaState), Is.True);
            sessions[0].States.Add(probe);
            pvs.ClearSessionState(sessions[0]);
            const int batches = 32;
            long expectedBytes = -1;
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            for (var pass = 0; pass < 16; pass++)
            {
                pool.UseThreadCache = (pass & 3) is 1 or 2;
                var beforeCpu = process.TotalProcessorTime;
                var before = GC.GetTotalAllocatedBytes(true);
                var gen0 = GC.CollectionCount(0); var gen1 = GC.CollectionCount(1); var gen2 = GC.CollectionCount(2);
                var watch = Stopwatch.StartNew();
                long bytes = 0;
                Parallel.For(0, sessions.Length, new ParallelOptions { MaxDegreeOfParallelism = 6 }, player =>
                {
                    var session = sessions[player];
                    long written = 0;
                    for (var batch = 0; batch < batches; batch++)
                    {
                        try
                        {
                            foreach (var (uid, meta) in packets[player])
                                session.States.Add(construct(players[player], uid, fromTick, meta, null));
                            var state = new NetworkGameState(fromTick, server.Timing.CurTick, 0,
                                session.States, session.PlayerStates, session.Deletions);
                            using var stream = RobustMemoryManager.GetMemoryStream();
                            serializer.SerializeDirect(stream, state);
                            written += stream.Length;
                        }
                        finally { pvs.ClearSessionState(session); }
                    }
                    Interlocked.Add(ref bytes, written);
                });
                watch.Stop();
                var cpuMs = (process.TotalProcessorTime - beforeCpu).TotalMilliseconds;
                var allocated = GC.GetTotalAllocatedBytes(true) - before;
                if (expectedBytes == -1) expectedBytes = bytes;
                Assert.That(bytes, Is.EqualTo(expectedBytes), "Both pool modes must serialize the same payload volume.");
                TestContext.Out.WriteLine("PVS_STATE_PREPARATION_PROFILE " + JsonSerializer.Serialize(new
                {
                    pass, threadCache = pool.UseThreadCache, statesPerPacket, delta, sessions = sessions.Length,
                    workers = 6, batches, elapsedMs = watch.Elapsed.TotalMilliseconds, cpuMs, allocated, bytes,
                    gen0 = GC.CollectionCount(0) - gen0, gen1 = GC.CollectionCount(1) - gen1, gen2 = GC.CollectionCount(2) - gen2,
                }));
            }
            pool.UseThreadCache = true;
        });
    }
}
