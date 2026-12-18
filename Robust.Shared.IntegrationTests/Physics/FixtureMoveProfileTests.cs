using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Threading;
using Robust.UnitTesting.Server;
using GameTiming = Robust.Shared.Timing.GameTiming;
using IGameTiming = Robust.Shared.Timing.IGameTiming;

namespace Robust.UnitTesting.Shared.Physics;

/// <summary>Deterministic synthetic physics A/B. Does not measure a content tick or live TPS.</summary>
[TestFixture, NonParallelizable, Explicit("Run in Release without concurrent builds or profiles.")]
public sealed class FixtureMoveProfileTests
{
    [TestCase(300)]
    [TestCase(3000)]
    public void GridSubstepScan(int sleepingGrids)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        var physics = em.System<SharedPhysicsSystem>();
        var maps = em.System<SharedMapSystem>();
        var transforms = em.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        EntityUid first = default;
        for (var i = 0; i < sleepingGrids + 8; i++)
        {
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(i * 128, 0));
            if (i == 0) first = grid;
            if (i >= 8) continue;
            physics.SetBodyType(grid, BodyType.Dynamic);
            physics.SetLinearVelocity(grid, new Vector2(30, 0));
        }
        var fixtures = em.System<FixtureSystem>();
        for (var i = 0; i < 4096; i++)
        {
            var uid = em.SpawnEntity(null, new EntityCoordinates(first, new Vector2(i % 64, i / 64)));
            var body = em.AddComponent<PhysicsComponent>(uid);
            fixtures.CreateFixture(uid, "body", new Fixture(new PhysShapeCircle(.1f), 1 << 20, 1 << 20, false), body: body);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
        }
        var estimate = typeof(SharedPhysicsSystem).GetMethod("GetGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<float, bool, int>>(physics);
        for (var i = 0; i < 100; i++) estimate(1f / 30, false);
        physics.DetailedDiagnostics = true;
        var phases = new Dictionary<string, long>();
        physics.DiagnosticTiming = (name, elapsed, _) => phases[name] = phases.GetValueOrDefault(name) + elapsed;
        estimate(1f / 30, false);
        var warming = Stopwatch.StartNew();
        while (warming.Elapsed.TotalSeconds < 3) estimate(1f / 30, false);
        const int calls = 500;
        for (var pass = 0; pass < 8; pass++)
        {
            var reuse = (pass & 3) is 1 or 2;
            cfg.SetCVar(CVars.ReuseGridSubstepCandidates, reuse);
            for (var i = 0; i < 10; i++) estimate(1f / 30, false);
            phases.Clear();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            var steps = 0;
            for (var i = 0; i < calls; i++)
                steps += estimate(1f / 30, false);
            var mean = Stopwatch.GetElapsedTime(started).TotalMilliseconds / calls;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(steps, Is.EqualTo(calls));
            Console.WriteLine("GRID_SUBSTEP_SCAN " + JsonSerializer.Serialize(new
            {
                synthetic = true, sleepingGrids, awakeGrids = 8, awakeCargo = 4096, pass, reuse, calls,
                meanMs = mean, allocatedBytes = bytes,
                gridScanMs = phases["physics.substeps.grid_scan"] * 1000d / Stopwatch.Frequency / calls,
                awakeScanMs = phases["physics.substeps.awake_speed_scan"] * 1000d / Stopwatch.Frequency / calls,
                neighborsMs = phases["physics.substeps.neighbor_search"] * 1000d / Stopwatch.Frequency / calls,
            }));
        }
        physics.DiagnosticTiming = null;
        em.FlushEntities();
    }

    [TestCase(false, 1, TestName = "FixtureMovesCargoOneWorker")]
    [TestCase(false, 6, TestName = "FixtureMovesCargoSixWorkers")]
    [TestCase(true, 1, TestName = "FixtureMovesPileOneWorker")]
    [TestCase(true, 6, TestName = "FixtureMovesPileSixWorkers")]
    public void PreparedBounds(bool pile, int workers)
        => Run(pile, workers, false);

    [TestCase(1), TestCase(6)]
    public void GridCandidateReuse(int workers) => Run(false, workers, true);

    private static void Run(bool pile, int workers, bool gridProfile)
    {
        var warmup = gridProfile ? 2000 : 30;
        var ticks = gridProfile ? 1000 : 120;
        const int inertEntities = 20000;
        var count = gridProfile ? 0 : pile ? 1024 : 4096;
        ulong? expected = null;
        float[][]? expectedState = null;
        using var process = Process.GetCurrentProcess();

        // ABBA repeated twice. Each pass reconstructs the same world and input,
        // including contacts and sleeping flags, instead of toggling a moving world.
        for (var pass = 0; pass < 8; pass++)
        {
            // A fresh simulation also resets entity IDs, broadphase trees, pools,
            // map IDs and solver history. FlushEntities alone retains this state.
            // The simulation's default mock records every CurTick read during
            // Dirty/Move. Those allocations and retained calls distort GC timing.
            var timing = new GameTiming { TickRate = 30, InSimulation = true };
            var sim = RobustServerSimulation.NewSimulation().RegisterDependencies(c =>
            {
                c.RegisterInstance<IGameTiming>(timing, overwrite: true);
                c.Register<IParallelManager, ParallelManager>(overwrite: true);
                c.Register<IParallelManagerInternal, ParallelManager>(overwrite: true);
            }).InitializeInstance();
            sim.Resolve<IParallelManagerInternal>().Initialize();
            var em = sim.Resolve<IEntityManager>();
            var cfg = sim.Resolve<IConfigurationManager>();
            cfg.SetCVar(CVars.NetTickrate, 30);
            cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
            cfg.SetCVar(CVars.ThreadParallelCount, workers);
            Assert.That(sim.Resolve<IParallelManager>().ParallelProcessCount, Is.EqualTo(workers));
            cfg.SetCVar(CVars.LocalGridSubsteps, true);
            var physics = em.System<SharedPhysicsSystem>();
            var maps = em.System<SharedMapSystem>();
            var transforms = em.System<SharedTransformSystem>();
            var fixtures = em.System<FixtureSystem>();
            var mode = (pass & 3) is 1 or 2;
            var preparationOverride = Environment.GetEnvironmentVariable("DL_FIXTURE_PREPARATION_OVERRIDE");
            var prepare = !gridProfile && (preparationOverride == "off" ? false : preparationOverride == "on" || mode);
            var reuseOverride = Environment.GetEnvironmentVariable("DL_GRID_REUSE_OVERRIDE");
            var reuse = gridProfile && (reuseOverride == "off" ? false : reuseOverride == "on" || mode);
            physics.DiagnosticTiming = null;
            physics.DetailedDiagnostics = false;
            cfg.SetCVar(CVars.PrepareFixtureMoves, prepare);
            cfg.SetCVar(CVars.ReuseGridSubstepCandidates, reuse);
            var map = sim.CreateMap();
            for (var i = 0; i < inertEntities; i++)
                em.SpawnEntity(null, new MapCoordinates(new Vector2(10000 + i % 200 * 2, i / 200 * 2), map.MapId));
            var grids = new List<EntityUid>();
            for (var g = 0; g < (pile ? 1 : 8); g++)
            {
                var grid = maps.CreateGridEntity(map.MapId);
                var tiles = new List<(Vector2i, Tile)>();
                for (var x = 0; x < 32; x++)
                for (var y = 0; y < 32; y++)
                    tiles.Add((new Vector2i(x, y), new Tile(1)));
                maps.SetTiles(grid, tiles);
                transforms.SetLocalPosition(grid, new Vector2(g * 128, 0));
                physics.SetBodyType(grid, BodyType.Dynamic);
                physics.SetLinearDamping(grid, em.GetComponent<PhysicsComponent>(grid), 0);
                physics.SetSleepingAllowed(grid, em.GetComponent<PhysicsComponent>(grid), false);
                physics.SetLinearVelocity(grid, new Vector2(gridProfile ? 30 : 3, 0));
                grids.Add(grid);
            }
            if (gridProfile)
            {
                for (var i = 0; i < 3000; i++)
                {
                    var grid = maps.CreateGridEntity(map.MapId);
                    maps.SetTile(grid, Vector2i.Zero, new Tile(1));
                    transforms.SetLocalPosition(grid, new Vector2(20000 + i * 128, 0));
                }
            }
            var bodies = new (EntityUid Uid, PhysicsComponent Body, TransformComponent Xform, Fixture Fixture)[count];
            for (var i = 0; i < count; i++)
            {
                var local = i / grids.Count;
                var spacing = pile ? .22f : .65f;
                var uid = em.SpawnEntity(null, new EntityCoordinates(grids[i % grids.Count],
                    new Vector2(1 + local % 32 * spacing, 1 + local / 32 * spacing)));
                var body = em.AddComponent<PhysicsComponent>(uid);
                IPhysShape shape = new PhysShapeCircle(.12f);
                if ((i & 1) != 0)
                {
                    var polygon = new PolygonShape();
                    polygon.SetAsBox(.12f, .12f);
                    shape = polygon;
                }
                var fixture = new Fixture(shape, 1 << 20, 1 << 20, pile);
                fixtures.CreateFixture(uid, "body", fixture, body: body);
                physics.SetBodyType(uid, BodyType.Dynamic, body: body);
                physics.SetSleepingAllowed(uid, body, false);
                physics.SetLinearDamping(uid, body, 0);
                physics.SetLinearVelocity(uid, new Vector2(pile ? ((i & 1) == 0 ? .05f : -.05f) : .5f, 0), body: body);
                bodies[i] = (uid, body, em.GetComponent<TransformComponent>(uid), fixture);
            }
            for (var tick = 0; tick < warmup; tick++)
            {
                physics.Update(1f / 30);
                timing.CurTick += 1;
            }

            var elapsed = new double[ticks];
            var phases = new Dictionary<string, long>();
            physics.DiagnosticTiming = (name, time, _) =>
            {
                if (time > 0)
                    phases[name] = phases.GetValueOrDefault(name) + time;
            };
            var allocated = GC.GetTotalAllocatedBytes(true);
            var pause = GC.GetTotalPauseDuration();
            var cpu = process.TotalProcessorTime;
            for (var tick = 0; tick < ticks; tick++)
            {
                var started = Stopwatch.GetTimestamp();
                physics.Update(1f / 30);
                elapsed[tick] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                timing.CurTick += 1;
            }
            var allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocated;
            var pauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds;
            var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            physics.DiagnosticTiming = null;
            var fingerprint = Fingerprint(bodies);
            foreach (var grid in grids)
            {
                var xform = em.GetComponent<TransformComponent>(grid);
                var body = em.GetComponent<PhysicsComponent>(grid);
                foreach (var value in new[] {xform.LocalPosition.X, xform.LocalPosition.Y, (float) xform.LocalRotation.Theta,
                             body.LinearVelocity.X, body.LinearVelocity.Y, body.AngularVelocity})
                    fingerprint = (fingerprint ^ (uint) BitConverter.SingleToInt32Bits(value)) * 1099511628211UL;
            }
            var actualState = new float[count][];
            for (var i = 0; i < count; i++)
            {
                var b = bodies[i];
                var bounds = b.Fixture.Proxies[0].AABB;
                actualState[i] = [b.Xform.LocalPosition.X, b.Xform.LocalPosition.Y, (float) b.Xform.LocalRotation.Theta,
                    b.Body.LinearVelocity.X, b.Body.LinearVelocity.Y, b.Body.AngularVelocity,
                    b.Body.Awake ? 1 : 0, b.Fixture.Contacts.Count, bounds.Left, bounds.Right, bounds.Bottom, bounds.Top];
            }
            if (expectedState != null && expected != fingerprint)
            {
                var differences = new List<object>();
                for (var i = 0; i < count && differences.Count < 4; i++)
                    if (!actualState[i].AsSpan().SequenceEqual(expectedState[i]))
                        differences.Add(new { index = i, expected = expectedState[i], actual = actualState[i] });
                Console.WriteLine("PROFILE_STATE_DIFFERENCE " + JsonSerializer.Serialize(new { pass, prepare, reuse, preparationOverride, reuseOverride, differences }));
            }
            expected ??= fingerprint;
            expectedState ??= actualState;
            Assert.That(fingerprint, Is.EqualTo(expected), "Both modes must produce identical poses, velocities, bounds and contact counts.");

            // Fine-grained counters are a separate validation sample. Their per-pair
            // clocks and result enumeration are deliberately outside the timed run.
            var counters = new Dictionary<string, int>();
            physics.DetailedDiagnostics = true;
            physics.DiagnosticTiming = (name, _, items) => counters[name] = counters.GetValueOrDefault(name) + items;
            physics.Update(1f / 30);
            Assert.That(counters["counter.physics.fixture_moves.prepared"], Is.EqualTo(
                counters["counter.physics.fixture_moves.applied"] + counters["counter.physics.fixture_moves.discarded"]));
            var mean = 0d;
            foreach (var ms in elapsed) mean += ms / ticks;
            var sorted = (double[]) elapsed.Clone();
            Array.Sort(sorted);
            var phaseMeanMs = new Dictionary<string, double>();
            foreach (var (phase, duration) in phases)
                phaseMeanMs[phase] = duration * 1000d / Stopwatch.Frequency / ticks;
            Console.WriteLine((gridProfile ? "GRID_CANDIDATE_AB " : "FIXTURE_MOVE_AB ") + JsonSerializer.Serialize(new
            {
                synthetic = true, contentTick = false, pile, workers, pass, prepare, reuse, preparationOverride,
                warmup, ticks, inertEntities, bodies = count, movingGrids = grids.Count, sleepingGrids = gridProfile ? 3000 : 0, fingerprint,
                physicsMeanMs = mean, physicsP95Ms = sorted[(int) Math.Ceiling(.95 * ticks) - 1],
                physicsP99Ms = sorted[(int) Math.Ceiling(.99 * ticks) - 1],
                jobsMeanMs = phaseMeanMs.GetValueOrDefault("physics.island_jobs_and_wait"),
                applyMeanMs = phaseMeanMs.GetValueOrDefault("physics.apply_body_updates"),
                phaseMeanMs, physicsSamplesMs = elapsed,
                allocatedBytes, pauseMs, cpuMs, validationCounters = counters,
            }));
            physics.DiagnosticTiming = null;
            em.FlushEntities();
        }
    }

    private static ulong Fingerprint((EntityUid Uid, PhysicsComponent Body, TransformComponent Xform, Fixture Fixture)[] bodies)
    {
        var hash = 14695981039346656037UL;
        void Add(float value) => hash = (hash ^ (uint) BitConverter.SingleToInt32Bits(value)) * 1099511628211UL;
        foreach (var (_, body, xform, fixture) in bodies)
        {
            Add(xform.LocalPosition.X); Add(xform.LocalPosition.Y); Add((float) xform.LocalRotation.Theta);
            Add(body.LinearVelocity.X); Add(body.LinearVelocity.Y); Add(body.AngularVelocity);
            Add(body.Awake ? 1 : 0); Add(fixture.Contacts.Count);
            foreach (var proxy in fixture.Proxies)
            {
                Add(proxy.AABB.Left); Add(proxy.AABB.Right); Add(proxy.AABB.Bottom); Add(proxy.AABB.Top);
            }
        }
        return hash;
    }
}
