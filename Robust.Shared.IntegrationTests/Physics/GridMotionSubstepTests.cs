using System;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Threading;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture(false)]
[TestFixture(true)]
public sealed class GridMotionSubstepTests(bool reuseCandidates)
{
    private ISimulationFactory NewSimulation()
    {
        IDependencyCollection? dependencies = null;
        return RobustServerSimulation.NewSimulation().RegisterDependencies(c =>
        {
            dependencies = c;
            c.Register<IParallelManager, ParallelManager>(overwrite: true);
            c.Register<IParallelManagerInternal, ParallelManager>(overwrite: true);
        }).ChangeCVar(cfg =>
        {
            dependencies!.Resolve<IParallelManagerInternal>().Initialize();
            cfg.SetCVar(CVars.ThreadParallelCount, 6);
            cfg.SetCVar(CVars.ReuseGridSubstepCandidates, reuseCandidates);
        });
    }

    [Test, Explicit("Run in Release without concurrent benchmarks.")]
    public void DenseCarrierScopeProfile()
    {
        var sim = NewSimulation().InitializeInstance();
        var e = sim.Resolve<IEntityManager>();
        var physics = e.System<SharedPhysicsSystem>();
        var maps = e.System<SharedMapSystem>();
        var fixtures = e.System<FixtureSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        var tiles = new List<(Vector2i, Tile)>();
        for (var i = 0; i < 4800; i++)
            tiles.Add((new Vector2i(i % 80, i / 80), new Tile(1)));
        maps.SetTiles(grid, tiles);
        physics.SetBodyType(grid, BodyType.Dynamic);
        physics.SetLinearVelocity(grid, new Vector2(0, 24));
        var expected = new HashSet<EntityUid> { grid.Owner };
        for (var i = 0; i < 4800; i++)
        {
            var uid = e.SpawnEntity(null, new EntityCoordinates(grid, new Vector2(i % 80 + .5f, i / 80 + .5f)));
            var body = e.AddComponent<PhysicsComponent>(uid);
            fixtures.CreateFixture(uid, "fixture", new Fixture(new PhysShapeCircle(.1f), 1, 1, false), body: body);
            physics.SetCanCollide(uid, true, body: body);
            expected.Add(uid);
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(SharedPhysicsSystem);
        var seeds = (HashSet<EntityUid>) type.GetField("_fastCollisionSeeds", flags)!.GetValue(physics)!;
        var scope = (HashSet<EntityUid>) type.GetField("_localStepBodies", flags)!.GetValue(physics)!;
        var build = type.GetMethod("BuildLocalStepScope", flags)!.CreateDelegate<Action<float>>(physics);
        seeds.Add(grid.Owner);
        var samples = new double[240];
        for (var i = 0; i < 100; i++)
            build(1f / 30);
        Assert.That(scope.SetEquals(expected), Is.True, $"members={scope.Count} grid={scope.Contains(grid.Owner)}");
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < samples.Length; i++)
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            build(1f / 30);
            samples[i] = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(scope.SetEquals(expected), Is.True);
        Array.Sort(samples);
        TestContext.Out.WriteLine($"DENSE_SCOPE bodies={scope.Count} median={samples[120]:F4} p95={samples[228]:F4} bytes={bytes}");
    }

    [Test, Explicit("Manual Release sweep profile at long-round grid counts.")]
    public void LongRoundGridSweepProfile()
    {
        // Exercise both a sparse and a busy map, comparing both modes on each.
        var stride = reuseCandidates ? 16 : 4;
        var sim = NewSimulation().InitializeInstance();
        var e = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        var maps = e.System<SharedMapSystem>();
        var transforms = e.System<SharedTransformSystem>();
        var physics = e.System<SharedPhysicsSystem>();
        var map = sim.CreateMap();
        for (var i = 0; i < 1648; i++)
        {
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(i / stride * 60 + i % stride * 3, 0));
            if (i % stride != 0)
            {
                physics.SetBodyType(grid, BodyType.Static);
                continue;
            }

            physics.SetBodyType(grid, BodyType.Dynamic);
            physics.SetLinearVelocity(grid, new Vector2(100, 0));
        }

        var estimate = typeof(SharedPhysicsSystem).GetMethod("EstimateGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<float, bool, int, HashSet<EntityUid>?, int>>(physics);
        var seeds = new HashSet<EntityUid>();
        var expected = estimate(1f / 30, false, 1, seeds);
        var order = seeds.ToArray();
        Assert.That(expected, Is.GreaterThan(1));
        Assert.That(order, Is.Not.Empty);
        for (var pass = 0; pass < 12; pass++)
        {
            var reuse = (pass & 3) is 1 or 2;
            cfg.SetCVar(CVars.ReuseGridSubstepCandidates, reuse);
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            var steps = 0;
            for (var tick = 0; tick < 200; tick++)
            {
                seeds.Clear();
                steps += estimate(1f / 30, false, 1, seeds);
            }
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(steps, Is.EqualTo(expected * 200));
            Assert.That(seeds.ToArray(), Is.EqualTo(order));
            TestContext.Out.WriteLine($"GRID_SWEEP stride={stride} pass={pass} reuse={reuse} ms={ms:F3} bytes={bytes}");
        }
    }

    [Test]
    public void ParallelSweepsPreserveSeedOrderAcrossMapsAndBodyChanges()
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        var maps = entities.System<SharedMapSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        var otherMap = sim.CreateMap();
        var ships = new List<EntityUid>();
        for (var i = 0; i < 400; i++)
        {
            var grid = maps.CreateGridEntity(i % 2 == 0 ? map.MapId : otherMap.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(i / 4 * 20 + i % 4 / 2 * 3, 0));
            if (i % 4 >= 2)
            {
                physics.SetBodyType(grid, BodyType.Static);
                continue;
            }

            ships.Add(grid);
            physics.SetBodyType(grid, BodyType.Dynamic);
            physics.SetLinearVelocity(grid, new Vector2(100, 0));
        }

        // Include a map-level projectile that needs bounds from its own fixture.
        var shot = entities.SpawnEntity(null, new MapCoordinates(new Vector2(-2, .5f), map.MapId));
        var body = entities.AddComponent<PhysicsComponent>(shot);
        entities.System<FixtureSystem>().CreateFixture(shot, "body",
            new Fixture(new PhysShapeCircle(.1f), 1, 1, true), body: body);
        physics.SetBodyType(shot, BodyType.Dynamic, body: body);
        physics.SetLinearVelocity(shot, new Vector2(240, 0), body: body);

        var estimate = typeof(SharedPhysicsSystem).GetMethod("EstimateGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<float, bool, int, HashSet<EntityUid>?, int>>(physics);
        var batches = 0;
        var thread = Environment.CurrentManagedThreadId;
        physics.DetailedDiagnostics = true;
        physics.DiagnosticTiming = (name, _, count) =>
        {
            Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(thread));
            if (name == "counter.physics.substeps.parallel_batches")
                batches = count;
        };

        void Compare(bool expectShot)
        {
            cfg.SetCVar(CVars.ThreadParallelCount, 1);
            var expected = new HashSet<EntityUid>();
            batches = 0;
            var steps = estimate(1f / 30, false, 1, expected);
            Assert.That(batches, Is.Zero);
            Assert.That(steps, Is.GreaterThan(1));
            Assert.That(expected.Contains(shot), Is.EqualTo(expectShot));
            var initial = estimate(1f / 30, false, 1, null);

            foreach (var threads in new[] { 2, 6, 12 })
            {
                cfg.SetCVar(CVars.ThreadParallelCount, threads);
                batches = 0;
                Assert.That(estimate(1f / 30, false, 1, null), Is.EqualTo(initial));
                Assert.That(batches, Is.GreaterThan(1));
                batches = 0;
                var actual = new HashSet<EntityUid>();
                Assert.That(estimate(1f / 30, false, 1, actual), Is.EqualTo(steps));
                Assert.That(batches, Is.GreaterThan(1));
                Assert.That(new List<EntityUid>(actual), Is.EqualTo(new List<EntityUid>(expected)));
            }
        }

        Compare(true);
        entities.DeleteEntity(shot);
        for (var i = 0; i < ships.Count; i += 3)
            physics.SetCanCollide(ships[i], false);
        Compare(false);
    }

    [Test]
    public void ReusedCandidatesMatchReferenceAcrossLifecycleChanges()
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        var maps = entities.System<SharedMapSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        var otherMap = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        var wall = maps.CreateGridEntity(map.MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        maps.SetTile(wall, Vector2i.Zero, new Tile(1));
        transforms.SetLocalPosition(wall, new Vector2(3, 0));
        physics.SetBodyType(grid, BodyType.Dynamic);
        physics.SetLinearVelocity(grid, new Vector2(100, 0));
        var estimate = typeof(SharedPhysicsSystem).GetMethod("EstimateGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Func<float, bool, int, HashSet<EntityUid>?, int>>(physics);
        void Compare(bool expectContact = false)
        {
            var reference = new HashSet<EntityUid>();
            var actual = new HashSet<EntityUid>();
            cfg.SetCVar(CVars.ReuseGridSubstepCandidates, false);
            var original = estimate(1f / 30, false, 1, reference);
            cfg.SetCVar(CVars.ReuseGridSubstepCandidates, true);
            var reused = estimate(1f / 30, false, 1, actual);
            Assert.That(reused, Is.EqualTo(original));
            Assert.That(actual.SetEquals(reference), Is.True);
            if (expectContact) Assert.That(actual, Does.Contain(grid.Owner).And.Contain(wall.Owner));
        }
        Compare(true);
        physics.SetAwake((grid.Owner, entities.GetComponent<PhysicsComponent>(grid)), false);
        Compare();
        physics.SetLinearVelocity(grid, new Vector2(100, 0));
        Compare(true);
        transforms.SetCoordinates(grid, new EntityCoordinates(otherMap.Uid, Vector2.Zero));
        Compare();
        transforms.SetCoordinates(grid, new EntityCoordinates(map.Uid, Vector2.Zero));
        physics.SetLinearVelocity(grid, new Vector2(100, 0));
        Compare(true);
        physics.SetCanCollide(grid, false);
        Compare();
        physics.SetCanCollide(grid, true);
        physics.SetLinearVelocity(grid, new Vector2(100, 0));
        Compare(true);
        entities.DeleteEntity(grid);
        Compare();
    }

    [Test]
    public void AdaptiveSubstepsShortenAfterFastMotionStops()
    {
        var sim = NewSimulation()
            .RegisterEntitySystems(systems => systems.LoadExtraSystemType<StopGridsAfterFirstStep>())
            .InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        cfg.SetCVar(CVars.LocalGridSubsteps, false);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var probe = entities.System<StopGridsAfterFirstStep>();
        var map = sim.CreateMap();
        for (var i = 0; i < 2; i++)
        {
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(i * 4, 0));
            physics.SetBodyType(grid, BodyType.Dynamic);
            physics.SetLinearVelocity(grid, new Vector2(i == 0 ? 200 : -200, 0));
            probe.Grids.Add(grid);
        }

        const float delta = 1f / 30;
        physics.Update(delta);

        Assert.Multiple(() =>
        {
            Assert.That(probe.FirstStep, Is.LessThan(delta / 2), "Approaching grids require fine initial steps.");
            Assert.That(probe.Steps, Is.LessThan(10), "The solver should return to coarse steps once the grids stop.");
            Assert.That(probe.Elapsed, Is.EqualTo(delta).Within(1e-6), "Repartitioning must simulate the full tick.");
        });
    }

    private sealed class StopGridsAfterFirstStep : EntitySystem
    {
        [Dependency] private SharedPhysicsSystem _physics = default!;

        public readonly List<EntityUid> Grids = new();
        public int Steps;
        public float FirstStep;
        public float Elapsed;

        public override void Initialize()
        {
            SubscribeLocalEvent<PhysicsUpdateAfterSolveEvent>(OnAfterSolve);
        }

        private void OnAfterSolve(ref PhysicsUpdateAfterSolveEvent ev)
        {
            Elapsed += ev.DeltaTime;
            if (++Steps != 1)
                return;

            FirstStep = ev.DeltaTime;
            foreach (var grid in Grids)
                _physics.SetLinearVelocity(grid, Vector2.Zero);
        }
    }

    [Test]
    public void CarriedLeafFollowsReparentingAndCollisionChangesAcrossLocalSteps()
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        cfg.SetCVar(CVars.LocalGridSubsteps, true);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        var ship = maps.CreateGridEntity(map.MapId);
        var obstacle = maps.CreateGridEntity(map.MapId);
        maps.SetTile(ship, Vector2i.Zero, new Tile(1));
        maps.SetTile(obstacle, Vector2i.Zero, new Tile(1));
        transforms.SetLocalPosition(obstacle, new Vector2(-1.35f, 0));
        physics.SetBodyType(ship, BodyType.Dynamic);

        // The intermediate transform has no physics. Its static descendant moves with the ship.
        var parent = entities.SpawnEntity(null, new EntityCoordinates(ship.Owner, new Vector2(.5f)));
        var leaf = entities.SpawnEntity(null, new EntityCoordinates(parent, Vector2.Zero));
        var body = entities.AddComponent<PhysicsComponent>(leaf);
        entities.System<FixtureSystem>().CreateFixture(leaf, "leaf",
            new Fixture(new PhysShapeCircle(.1f), 1, 1, false), body: body);
        physics.SetCanCollide(leaf, true, body: body);
        var sizes = new List<int>();
        physics.DiagnosticTiming = (name, _, count) =>
        {
            if (name == "physics.local_build_scope")
                sizes.Add(count);
        };
        void Step()
        {
            transforms.SetLocalPosition(ship, Vector2.Zero);
            physics.SetLinearVelocity(ship, new Vector2(0, 24));
            physics.Update(1f / 30);
        }

        try
        {
            Step();
            transforms.SetCoordinates(parent, new EntityCoordinates(map.Uid, new Vector2(500)));
            Step();
            transforms.SetCoordinates(parent, new EntityCoordinates(ship.Owner, new Vector2(.5f)));
            Step();
            physics.SetCanCollide(leaf, false, body: body);
            Step();
        }
        finally
        {
            physics.DiagnosticTiming = null;
        }

        Assert.That(sizes, Is.EqualTo(new[] { 2, 1, 2, 1 }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FastGridCollisionOnlySubstepsNearbyAndJointedBodies(bool attachDuringCollision)
    {
        var sim = NewSimulation()
            .RegisterEntitySystems(systems => systems.LoadExtraSystemType<AttachOnImpact>())
            .InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var joints = entities.System<SharedJointSystem>();
        var map = sim.CreateMap();

        var grid = maps.CreateGridEntity(map.MapId);
        var wall = maps.CreateGridEntity(map.MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        maps.SetTile(wall, Vector2i.Zero, new Tile(1));
        transforms.SetLocalPosition(wall, new Vector2(3, 0));
        physics.SetBodyType(grid, BodyType.Dynamic);
        physics.SetLinearVelocity(grid, new Vector2(240, 0));

        Entity<PhysicsComponent> BodyAt(float x, float speed)
        {
            var uid = entities.SpawnEntity(null, new MapCoordinates(x, 0, map.MapId));
            var body = entities.AddComponent<PhysicsComponent>(uid);
            entities.System<FixtureSystem>().CreateFixture(uid, "body",
                new Fixture(new PhysShapeCircle(0.1f), 1, 1, true), body: body);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetLinearVelocity(uid, new Vector2(speed, 0), body: body);
            return (uid, body);
        }

        // The joint endpoint is outside the spatial search around the collision.
        var coupled = BodyAt(-80, 240);
        var impact = entities.System<AttachOnImpact>();
        if (attachDuringCollision)
        {
            impact.Grid = grid;
            impact.Peer = coupled;
        }
        else
        {
            joints.CreateDistanceJoint(grid, coupled);
            joints.Update(1f / 30);
        }

        var distant = BodyAt(100, 12);
        physics.SetLinearDamping(distant, distant.Comp, 6);

        var phases = new Dictionary<string, (int Calls, int Items)>();
        physics.DiagnosticTiming = (name, _, items) =>
        {
            var sample = phases.GetValueOrDefault(name);
            phases[name] = (sample.Calls + 1, sample.Items + items);
        };
        try
        {
            physics.Update(1f / 30);
        }
        finally
        {
            physics.DiagnosticTiming = null;
        }

        Assert.Multiple(() =>
        {
            Assert.That(transforms.GetWorldPosition(grid).X, Is.LessThan(2.2f), "The fast hull should stop at the wall.");
            Assert.That(coupled.Comp.LinearVelocity.X, Is.LessThan(20), "The wall impulse should reach the distant joint endpoint.");
            Assert.That(impact.CreatedJoint, Is.EqualTo(attachDuringCollision));
            Assert.That(distant.Comp.LinearVelocity.X, Is.EqualTo(12 * 0.9f * 0.9f).Within(1e-5),
                "A late join must leave independent bodies at their ordinary cadence.");
            Assert.That(transforms.GetWorldPosition(distant).X, Is.EqualTo(100.342f).Within(1e-3),
                "An independent body must advance for the full tick.");
            Assert.That(phases.GetValueOrDefault("physics.estimate_substeps").Calls, Is.Positive);
            Assert.That(phases.GetValueOrDefault("physics.local_estimate_substeps").Items, Is.Positive);
            Assert.That(phases.GetValueOrDefault("physics.local_build_scope").Items, Is.Positive);
            Assert.That(phases.GetValueOrDefault("physics.local_join_bodies").Calls, Is.Positive);
            Assert.That(phases.GetValueOrDefault("physics.local_clear_forces").Calls, Is.Positive);
            if (attachDuringCollision)
                Assert.That(phases.GetValueOrDefault("physics.local_join_bodies").Items, Is.Positive);
        });
    }

    private sealed class AttachOnImpact : EntitySystem
    {
        [Dependency] private SharedJointSystem _joints = default!;

        public EntityUid Grid;
        public EntityUid Peer;
        public bool CreatedJoint;

        public override void Initialize()
        {
            SubscribeLocalEvent<PhysicsComponent, StartCollideEvent>(OnStartCollide);
        }

        private void OnStartCollide(Entity<PhysicsComponent> entity, ref StartCollideEvent ev)
        {
            if (entity.Owner != Grid || CreatedJoint)
                return;

            CreatedJoint = true;
            _joints.CreateDistanceJoint(Grid, Peer);
            _joints.Update(0);
        }
    }

    [Test]
    public void FastGridContactCanJoinAfterTheFirstSubstep()
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();

        EntityUid GridAt(float x)
        {
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(x, 0));
            return grid;
        }

        var fast = GridAt(0);
        GridAt(5); // This wall requests the initial fine steps.
        var late = GridAt(80);
        physics.SetBodyType(fast, BodyType.Dynamic);
        physics.SetBodyType(late, BodyType.Dynamic);
        physics.SetLinearVelocity(fast, new Vector2(240, 0));

        var distant = entities.SpawnEntity(null, new MapCoordinates(200, 0, map.MapId));
        var distantBody = entities.AddComponent<PhysicsComponent>(distant);
        entities.System<FixtureSystem>().CreateFixture(distant, "body",
            new Fixture(new PhysShapeCircle(0.1f), 1, 1, true), body: distantBody);
        physics.SetBodyType(distant, BodyType.Dynamic, body: distantBody);
        physics.SetLinearDamping(distant, distantBody, 6);
        physics.SetLinearVelocity(distant, new Vector2(12, 0), body: distantBody);

        var inserted = false;
        void OnMove(ref MoveEvent ev)
        {
            if (ev.Sender != fast || inserted)
                return;

            inserted = true;
            transforms.SetLocalPosition(late, new Vector2(2.5f, 0));
        }

        transforms.OnGlobalMoveEvent += OnMove;
        try
        {
            physics.Update(1f / 30);
        }
        finally
        {
            transforms.OnGlobalMoveEvent -= OnMove;
        }

        Assert.Multiple(() =>
        {
            Assert.That(inserted, Is.True);
            Assert.That(transforms.GetWorldPosition(late).X, Is.GreaterThan(2.6f),
                "The late grid should receive an impulse from the fast grid.");
            Assert.That(transforms.GetWorldPosition(fast).X, Is.LessThan(transforms.GetWorldPosition(late).X),
                "The fast grid must stay on the near side of the new contact.");
            Assert.That(distantBody.LinearVelocity.X, Is.EqualTo(12 * 0.9f * 0.9f).Within(1e-5),
                "Late contacts must leave unrelated bodies at the ordinary cadence.");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DistantFastBodyDoesNotAmplifyNearbySlowCollision(bool differentMap)
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        var obstacle = maps.CreateGridEntity(map.MapId);
        maps.SetTile(obstacle, Vector2i.Zero, new Tile(1));
        transforms.SetLocalPosition(obstacle, new Vector2(1.2f, 0));
        var body = entities.GetComponent<PhysicsComponent>(grid);
        physics.SetBodyType(grid, BodyType.Dynamic, body: body);
        physics.SetLinearVelocity(grid, Vector2.UnitX, body: body);

        var fastMap = differentMap ? sim.CreateMap().MapId : map.MapId;
        var fast = entities.SpawnEntity(null, new MapCoordinates(new Vector2(1000, 0), fastMap));
        var fastBody = entities.AddComponent<PhysicsComponent>(fast);
        entities.System<FixtureSystem>().CreateFixture(fast, "body",
            new Fixture(new PhysShapeCircle(0.1f), 1, 1, true), body: fastBody);
        physics.SetBodyType(fast, BodyType.Dynamic, body: fastBody);
        physics.SetLinearVelocity(fast, new Vector2(300, 0), body: fastBody);

        var method = typeof(SharedPhysicsSystem).GetMethod("GetGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var baseline = (int) method.Invoke(physics, new object[] {1f / 30, false})!;
        Assert.That(baseline, Is.EqualTo(2),
            "An unrelated fast body must not increase the work for a slow nearby grid collision.");
        var samples = new Dictionary<string, (long Elapsed, int Count)>();
        physics.DiagnosticTiming = (name, elapsed, count) => samples[name] = (elapsed, count);
        method.Invoke(physics, new object[] {1f / 30, false});
        Assert.That(samples.Keys.Any(x => x.StartsWith("counter.")), Is.False,
            "Coarse diagnostics must not enable per-operation measurements.");
        samples.Clear();
        physics.DetailedDiagnostics = true;
        var measured = (int) method.Invoke(physics, new object[] {1f / 30, false})!;
        Assert.Multiple(() =>
        {
            Assert.That(measured, Is.EqualTo(baseline));
            Assert.That(samples["counter.physics.substeps.grids_scanned"].Count, Is.EqualTo(2));
            Assert.That(samples["counter.physics.substeps.grids_eligible"].Count, Is.EqualTo(1));
            Assert.That(samples["counter.physics.substeps.neighbor_grids_searched"].Count, Is.EqualTo(1));
            Assert.That(samples["physics.substeps.grid_scan"].Elapsed, Is.GreaterThanOrEqualTo(0));
            Assert.That(samples.ContainsKey("physics.substeps.awake_speed_scan"), Is.True);
            Assert.That(samples.ContainsKey("physics.substeps.neighbor_search"), Is.True);
        });
    }

    [TestCase(100f, false)]
    [TestCase(300f, false)]
    [TestCase(400f, false)]
    [TestCase(300f, true)]
    public void NearbyNonGridBodySubstepsFollowRelativeSweep(float speed, bool movingAway)
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        var body = entities.GetComponent<PhysicsComponent>(grid);
        physics.SetBodyType(grid, BodyType.Dynamic, body: body);
        physics.SetLinearVelocity(grid, -Vector2.UnitX, body: body);
        var fast = entities.SpawnEntity(null, new MapCoordinates(new Vector2(-2, 0.5f), map.MapId));
        var fastBody = entities.AddComponent<PhysicsComponent>(fast);
        entities.System<FixtureSystem>().CreateFixture(fast, "body",
            new Fixture(new PhysShapeCircle(0.1f), 1, 1, true), body: fastBody);
        physics.SetBodyType(fast, BodyType.Dynamic, body: fastBody);
        physics.SetLinearVelocity(fast, new Vector2(movingAway ? -speed : speed, 0), body: fastBody);

        var method = typeof(SharedPhysicsSystem).GetMethod("GetGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var steps = (int) method.Invoke(physics, new object[] {1f / 30, false})!;
        if (movingAway)
            Assert.That(steps, Is.EqualTo(2), "A receding body cannot hit the hull during this tick.");
        else
            Assert.That(steps, Is.GreaterThanOrEqualTo((int) MathF.Ceiling((speed + 1) / 30 / 0.5f)));
    }

    [TestCase(-1f, false)]
    [TestCase(-4f, true)]
    public void DiagonalSweepOnlySubstepsForSimultaneousOverlap(float startY, bool crossesGrid)
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        physics.SetBodyType(grid, BodyType.Dynamic);
        physics.SetLinearVelocity(grid, -Vector2.UnitX);

        var debris = entities.SpawnEntity(null, new MapCoordinates(new Vector2(-4, startY), map.MapId));
        var body = entities.AddComponent<PhysicsComponent>(debris);
        entities.System<FixtureSystem>().CreateFixture(debris, "body",
            new Fixture(new PhysShapeCircle(0.1f), 1, 1, true), body: body);
        physics.SetBodyType(debris, BodyType.Dynamic, body: body);
        physics.SetLinearVelocity(debris, new Vector2(200, 200), body: body);

        var method = typeof(SharedPhysicsSystem).GetMethod("GetGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var steps = (int) method.Invoke(physics, new object[] { 1f / 30, false })!;
        Assert.That(steps, crossesGrid ? Is.GreaterThan(2) : Is.EqualTo(2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NearbyFastGridsUseRelativeMotion(bool approaching)
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        for (var i = 0; i < 2; i++)
        {
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(i * 4, 0));
            var body = entities.GetComponent<PhysicsComponent>(grid);
            physics.SetBodyType(grid, BodyType.Dynamic, body: body);
            physics.SetLinearVelocity(grid, new Vector2(i == 1 && approaching ? -200 : 200, 0), body: body);
        }
        var method = typeof(SharedPhysicsSystem).GetMethod("GetGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var steps = (int) method.Invoke(physics, new object[] {1f / 30, false})!;
        Assert.That(steps, Is.EqualTo(approaching ? 27 : 2));
    }

    [TestCase(100f)]
    [TestCase(200f)]
    [TestCase(400f)]
    public void FastDebrisContactsOutsideOfHull(float speed)
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        var hull = maps.CreateGridEntity(map.MapId);
        for (var x = 0; x < 12; x++)
        for (var y = 0; y < 6; y++)
            maps.SetTile(hull, new Vector2i(x, y), new Tile(1));
        var debris = maps.CreateGridEntity(map.MapId);
        maps.SetTile(debris, Vector2i.Zero, new Tile(1));
        transforms.SetLocalPosition(debris, new Vector2(-2, 2));
        var body = entities.GetComponent<PhysicsComponent>(debris);
        physics.SetBodyType(debris, BodyType.Dynamic, body: body);
        physics.SetSleepingAllowed(debris, body, false);
        physics.SetLinearVelocity(debris, new Vector2(speed, 0), body: body);
        physics.Update(1f / 30);
        physics.Update(1f / 30);
        Assert.That(transforms.GetWorldPosition(debris).X, Is.LessThan(0.05f), "Debris must be stopped at the outside, not deep inside the hull");
    }

    [Test]
    public void EmptySpaceKeepsConfiguredSubsteps()
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 60);
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        var body = entities.GetComponent<PhysicsComponent>(grid);
        physics.SetBodyType(grid, BodyType.Dynamic, body: body);
        physics.SetLinearVelocity(grid, new Vector2(400, 0), body: body);
        var method = typeof(SharedPhysicsSystem).GetMethod("GetGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.That((int) method.Invoke(physics, new object[] {1f / 30, false})!, Is.EqualTo(2));
    }
    [Test]
    public void RotationOfLongGridAlsoIncreasesSubsteps()
    {
        var sim = NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        for (var x = 0; x < 40; x++)
            maps.SetTile(grid, new Vector2i(x, 0), new Tile(1));
        var obstacle = maps.CreateGridEntity(map.MapId);
        maps.SetTile(obstacle, new Vector2i(39, 2), new Tile(1));
        var body = entities.GetComponent<PhysicsComponent>(grid);
        physics.SetBodyType(grid, BodyType.Dynamic, body: body);
        physics.SetFixedRotation(grid, false, body: body);
        physics.SetAngularVelocity(grid, 2f, body: body);
        var method = typeof(SharedPhysicsSystem).GetMethod("GetGridMotionSubsteps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.That((int) method.Invoke(physics, new object[] {1f / 30, false})!, Is.GreaterThan(2));
    }
}
