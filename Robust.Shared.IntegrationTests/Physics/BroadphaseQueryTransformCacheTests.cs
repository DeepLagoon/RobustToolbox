using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Reflection;
using Robust.Shared.Threading;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture, NonParallelizable]
public sealed class BroadphaseQueryTransformCacheTests
{
    [TestCase(false), TestCase(true)]
    public void RotatedGridsAndMapFallbackPreserveContactsAndMainThreadCallbacks(bool parallel)
    {
        var scene = new Scene(parallel);
        var first = scene.Grid(new Vector2(10, 20), new Angle(.2));
        var second = scene.Grid(new Vector2(10, 20), new Angle(-.2));
        var pairs = new List<(Body Moving, Body Support)>();
        for (var i = 0; i < 16; i++)
        {
            var world = new Vector2(14 + 2 * (i % 4), 24 + 2 * (i / 4));
            pairs.Add((scene.AtWorld(first, world, BodyType.Dynamic), scene.AtWorld(second, world, BodyType.Static)));
        }
        pairs.Add((scene.Spawn(scene.Map, new Vector2(100, 100), BodyType.Dynamic),
            scene.Spawn(scene.Map, new Vector2(100, 100), BodyType.Static)));
        var supports = pairs.ToDictionary(pair => pair.Moving.Uid, pair => pair.Support.Uid);
        var expectedOrder = scene.Physics.MoveBuffer.Where(proxy => supports.ContainsKey(proxy.Entity))
            .SelectMany(proxy => new[] { proxy.Entity, supports[proxy.Entity] }).ToArray();
        Assert.That(scene.Physics.MoveBuffer.Count, Is.GreaterThan(32), "Exercise several existing 16-proxy jobs.");

        scene.Broadphase.FindNewContacts();
        foreach (var (moving, support) in pairs)
            Assert.That(moving.Fixture.Contacts.ContainsKey(support.Fixture), Is.True);
        if (!parallel)
            Assert.That(scene.Recorder.Calls, Is.EqualTo(expectedOrder), "Keep serial pair/filter callback order.");
        scene.AssertMainCallbacks();
        scene.Physics.CollideContacts();
        foreach (var (moving, support) in pairs)
            Assert.That(moving.Fixture.Contacts[support.Fixture].IsTouching, Is.True);
    }

    [TestCase(false), TestCase(true)]
    public void SourceAndTargetGridMatricesAreFreshOnTheNextPass(bool moveTarget)
    {
        var scene = new Scene(false);
        var origin = new Vector2(10, 20);
        var first = scene.Grid(origin, new Angle(.2));
        var second = scene.Grid(origin, new Angle(-.2));
        var world = new Vector2(18, 28);
        var moving = scene.AtWorld(first, world, BodyType.Dynamic);
        var support = scene.AtWorld(second, world, BodyType.Static);
        scene.Broadphase.FindNewContacts();
        Assert.That(moving.Fixture.Contacts.ContainsKey(support.Fixture), Is.True);
        scene.Physics.DestroyContacts(moving.Component);
        Assert.That(moving.Fixture.Contacts.ContainsKey(support.Fixture), Is.False, "Destroy the previous pass's contact before testing a new query.");
        Assert.That(scene.Entities.GetComponent<TransformComponent>(moving.Uid).Broadphase?.Uid, Is.EqualTo(first));
        Assert.That(scene.Entities.GetComponent<TransformComponent>(support.Uid).Broadphase?.Uid, Is.EqualTo(second));

        var changed = moveTarget ? second : first;
        scene.Xforms.SetLocalPosition(changed, origin + new Vector2(3, 0));
        var movingWorld = scene.Xforms.GetWorldPosition(moving.Uid);
        var supportWorld = scene.Xforms.GetWorldPosition(support.Uid);
        Assert.That(Vector2.Distance(movingWorld, supportWorld), Is.EqualTo(3).Within(.001), "The fixture must actually separate the two bodies.");
        scene.Broadphase.TouchProxies(moving.Fixture);
        scene.Broadphase.FindNewContacts();
        Assert.That(moving.Fixture.Contacts.ContainsKey(support.Fixture), Is.False,
            "Check before manifold pruning can hide a stale broadphase transform.");

        scene.Xforms.SetLocalPosition(changed, origin);
        scene.Xforms.SetLocalRotation(changed, new Angle(.31));
        var changedBody = moveTarget ? support : moving;
        scene.Xforms.SetLocalPosition(changedBody.Uid, Vector2.Transform(world, scene.Xforms.GetInvWorldMatrix(changed)));
        scene.Broadphase.TouchProxies(moving.Fixture);
        scene.Broadphase.TouchProxies(support.Fixture);
        scene.Broadphase.FindNewContacts();
        Assert.That(moving.Fixture.Contacts.ContainsKey(support.Fixture), Is.True);
        scene.AssertMainCallbacks();
    }

    [TestCase(false), TestCase(true)]
    public void MovingGridStillWakesSleepingCrossBroadphaseBodies(bool parallel)
    {
        var scene = new Scene(parallel);
        var grid = scene.Grid(Vector2.Zero, Angle.Zero);
        var cargo = scene.Spawn(grid, new Vector2(8, 8), BodyType.Dynamic, hard: true);
        var outside = scene.Spawn(scene.Map, new Vector2(48, 8), BodyType.Dynamic, hard: true);
        scene.Entities.GetComponent<TransformComponent>(outside.Uid).GridTraversal = false;
        scene.Physics.SetAwake((cargo.Uid, cargo.Component), false);
        scene.Physics.SetAwake((outside.Uid, outside.Component), false);
        scene.Broadphase.FindNewContacts();
        Assert.That(cargo.Fixture.Contacts.ContainsKey(outside.Fixture), Is.False);
        scene.Xforms.SetLocalPosition(grid, new Vector2(40, 0));
        Assert.That(cargo.Component.Awake, Is.False, "Carrier movement alone must not wake cargo.");
        Assert.That(outside.Component.Awake, Is.False);

        scene.Broadphase.FindNewContacts();
        Assert.Multiple(() =>
        {
            Assert.That(cargo.Component.Awake, Is.True);
            Assert.That(outside.Component.Awake, Is.True);
            Assert.That(cargo.Fixture.Contacts.ContainsKey(outside.Fixture), Is.True);
            Assert.That(scene.Entities.GetComponent<TransformComponent>(outside.Uid).ParentUid, Is.EqualTo(scene.Map));
        });
        scene.AssertMainCallbacks();
    }

    [TestCase(false), TestCase(true)]
    public void MoreThanThirtyTwoBroadphasesStillUseTheMapFallback(bool parallel)
    {
        var scene = new Scene(parallel);
        var supports = new List<Body>();
        for (var i = 0; i < 32; i++)
        {
            var grid = scene.Grid(Vector2.Zero, Angle.Zero, side: 1);
            supports.Add(scene.Spawn(grid, new Vector2(.5f, .5f), BodyType.Static));
        }
        var moving = scene.Spawn(scene.Map, new Vector2(.5f, .5f), BodyType.Dynamic);
        scene.Entities.GetComponent<TransformComponent>(moving.Uid).GridTraversal = false;
        scene.Broadphase.FindNewContacts();
        Assert.That(moving.Fixture.Contacts.Count, Is.EqualTo(32));
        foreach (var support in supports)
            Assert.That(moving.Fixture.Contacts.ContainsKey(support.Fixture), Is.True);
        scene.AssertMainCallbacks();
    }

    private sealed record Body(EntityUid Uid, PhysicsComponent Component, Fixture Fixture);

    private sealed class Scene
    {
        public readonly IEntityManager Entities;
        public readonly SharedMapSystem Maps;
        public readonly SharedTransformSystem Xforms;
        public readonly SharedPhysicsSystem Physics;
        public readonly SharedBroadphaseSystem Broadphase;
        public readonly FixtureSystem Fixtures;
        public readonly FilterRecorder Recorder;
        public readonly EntityUid Map;
        private readonly MapId _mapId;

        public Scene(bool parallel)
        {
            var simulation = RobustServerSimulation.NewSimulation()
                .RegisterEntitySystems(factory => factory.LoadExtraSystemType<FilterRecorder>())
                .InitializeInstance();
            Entities = simulation.Resolve<IEntityManager>();
            Maps = Entities.System<SharedMapSystem>();
            Xforms = Entities.System<SharedTransformSystem>();
            Physics = Entities.System<SharedPhysicsSystem>();
            Broadphase = Entities.System<SharedBroadphaseSystem>();
            Fixtures = Entities.System<FixtureSystem>();
            Recorder = Entities.System<FilterRecorder>();
            Recorder.MainThread = Environment.CurrentManagedThreadId;
            if (parallel)
            {
                // The simulation's normal TestingParallelManager executes serially.
                var actual = new ParallelManager();
                simulation.Collection.InjectDependencies(actual, oneOff: true);
                actual.Initialize();
                var field = typeof(SharedBroadphaseSystem).GetField("_parallel", BindingFlags.Instance | BindingFlags.NonPublic)!;
                field.SetValue(Broadphase, actual);
                Assert.That(field.GetValue(Broadphase), Is.SameAs(actual));
            }
            (Map, _mapId) = simulation.CreateMap();
        }

        public EntityUid Grid(Vector2 position, Angle rotation, int side = 16)
        {
            var grid = Maps.CreateGridEntity(_mapId);
            var tiles = new List<(Vector2i, Tile)>();
            for (var x = 0; x < side; x++)
            for (var y = 0; y < side; y++)
                tiles.Add((new Vector2i(x, y), new Tile(1)));
            Maps.SetTiles(grid, tiles);
            Xforms.SetLocalPosition(grid, position);
            Xforms.SetLocalRotation(grid, rotation);
            return grid.Owner;
        }

        public Body AtWorld(EntityUid grid, Vector2 world, BodyType type) =>
            Spawn(grid, Vector2.Transform(world, Xforms.GetInvWorldMatrix(grid)), type);

        public Body Spawn(EntityUid parent, Vector2 local, BodyType type, bool hard = false)
        {
            var uid = Entities.SpawnEntity(null, new EntityCoordinates(parent, local));
            // TransformStartup can traverse to another overlapping grid before SpawnEntity returns.
            // Restore the requested carrier before creating proxies; this fixture tests cross-grid
            // contacts rather than traversal selection between several overlapping floors.
            var xform = Entities.GetComponent<TransformComponent>(uid);
            xform.GridTraversal = false;
            Xforms.SetCoordinates(uid, new EntityCoordinates(parent, local));
            Assert.That(xform.ParentUid, Is.EqualTo(parent));
            var body = Entities.AddComponent<PhysicsComponent>(uid);
            Physics.SetBodyType(uid, type, body: body);
            const int layer = 1 << 20;
            var fixture = new Fixture(new PhysShapeCircle(.2f), layer, layer, hard);
            Fixtures.CreateFixture(uid, "body", fixture, body: body);
            Physics.SetCanCollide(uid, true, body: body);
            if (type == BodyType.Dynamic)
                Physics.WakeBody(uid, body: body);
            Recorder.Tracked.Add(uid);
            return new Body(uid, body, fixture);
        }

        public void AssertMainCallbacks()
        {
            Assert.That(Recorder.Calls, Is.Not.Empty);
            Assert.That(Recorder.OffThread, Is.False, "Contact filters must remain after the parallel job barrier.");
        }
    }

    [Reflect(false)]
    private sealed class FilterRecorder : EntitySystem
    {
        public readonly HashSet<EntityUid> Tracked = new();
        public readonly List<EntityUid> Calls = new();
        public int MainThread;
        public bool OffThread;
        public override void Initialize() => SubscribeLocalEvent<PhysicsComponent, PreventCollideEvent>(OnFilter);
        private void OnFilter(EntityUid uid, PhysicsComponent component, ref PreventCollideEvent args)
        {
            if (!Tracked.Contains(uid))
                return;
            OffThread |= Environment.CurrentManagedThreadId != MainThread;
            Calls.Add(uid);
        }
    }
}
