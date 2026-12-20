using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Numerics;
using System.Text.Json;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class CrossBroadphaseContactCacheTests
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void GridTransformsStayFreshAcrossPassesAndFilterCallbacks(bool duringCallback, bool detailed)
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterEntitySystems(s => s.LoadExtraSystemType<MoveGridOnFilter>()).InitializeInstance();
        var e = sim.Resolve<IEntityManager>();
        var map = sim.CreateMap();
        var maps = e.System<SharedMapSystem>();
        var xforms = e.System<SharedTransformSystem>();
        var physics = e.System<SharedPhysicsSystem>();
        var samples = new Dictionary<string, (long Elapsed, int Count)>();
        physics.DiagnosticTiming = (name, elapsed, count) => samples[name] = (elapsed, count);
        physics.DetailedDiagnostics = detailed;
        var fixtures = e.System<FixtureSystem>();
        var first = maps.CreateGridEntity(map.MapId);
        var second = maps.CreateGridEntity(map.MapId);
        for (var i = 0; i < 10; i++)
        {
            maps.SetTile(first, new Robust.Shared.Maths.Vector2i(i, 0), new Tile(1));
            maps.SetTile(second, new Robust.Shared.Maths.Vector2i(i, 0), new Tile(1));
        }
        xforms.SetLocalPosition(second, new Vector2(0, 10));
        var probe = e.System<MoveGridOnFilter>();
        const int layer = 1 << 20;
        (EntityUid Uid, PhysicsComponent Body, TransformComponent Xform, Fixture Fixture) Body(EntityUid parent, int i)
        {
            var uid = e.SpawnEntity(null, new EntityCoordinates(parent, new Vector2(i * 4 + .5f, .5f)));
            var body = e.AddComponent<PhysicsComponent>(uid);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetSleepingAllowed(uid, body, false);
            fixtures.CreateFixture(uid, "body", new Fixture(new PhysShapeCircle(.25f), layer, layer, false), body: body);
            physics.SetCanCollide(uid, true, body: body);
            physics.WakeBody(uid, body: body);
            return (uid, body, e.GetComponent<TransformComponent>(uid), e.GetComponent<FixturesComponent>(uid).Fixtures["body"]);
        }
        var pairs = new List<(Fixture A, Fixture B)>();
        Contact? filtered = null;
        for (var i = 0; i < 3; i++)
        {
            var a = Body(first, i);
            var b = Body(second, i);
            physics.AddPair((a.Uid, a.Body, a.Xform), (b.Uid, b.Body, b.Xform),
                "body", "body", a.Fixture, 0, b.Fixture, 0, a.Body, b.Body);
            pairs.Add((a.Fixture, b.Fixture));
            if (i == 1) { probe.Target = a.Uid; filtered = a.Fixture.Contacts[b.Fixture]; }
        }
        xforms.SetLocalPosition(second, Vector2.Zero);
        physics.CollideContacts();
        Assert.That(pairs.All(p => p.A.Contacts[p.B].IsTouching), Is.True);
        if (detailed)
        {
            Assert.That(samples["counter.contacts.filter.active_at_start"].Count, Is.EqualTo(3));
            Assert.That(samples["counter.contacts.filter.visited"].Count, Is.EqualTo(3));
            Assert.That(samples["counter.contacts.filter.cross_grid"].Count, Is.EqualTo(3));
            Assert.That(samples["counter.contacts.filter.geometry_checks"].Count, Is.EqualTo(3));
            Assert.That(samples["counter.contacts.filter.removed"].Count, Is.Zero);
        }
        if (duringCallback)
        {
            probe.Grid = second;
            probe.Armed = true;
            filtered!.Flags |= ContactFlags.Filter;
        }
        else
            xforms.SetLocalPosition(second, new Vector2(100, 0));
        physics.CollideContacts();
        Assert.That(pairs[2].A.Contacts.ContainsKey(pairs[2].B), Is.False,
            "A later pair must not use the grid pose cached before a filtering callback.");
        Assert.That(probe.Armed, Is.False);
        if (detailed)
        {
            Assert.That(samples["counter.contacts.filter.removed"].Count, Is.EqualTo(duringCallback ? 2 : 3));
            Assert.That(samples["counter.contacts.filter.refiltered"].Count, Is.EqualTo(duringCallback ? 1 : 0));
            Assert.That(samples.ContainsKey("contacts.filter.end_events"), Is.True);
            Assert.That(samples.Values.All(s => s.Elapsed >= 0), Is.True);
        }
        else
            Assert.That(samples.Keys.Any(x => x.StartsWith("counter.")), Is.False);
    }

    [TestCase(false), TestCase(true), Explicit("Isolated aged-world contact benchmark")]
    public void AgedWorldContactProfile(bool crossGrid) => ProfileContacts(crossGrid, false);

    [Test, Explicit("Run in Release with 9000 contacts outside a local substep.")]
    public void ComplementContactProfile() => ProfileContacts(true, true);

    private static void ProfileContacts(bool crossGrid, bool complement)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var e = sim.Resolve<IEntityManager>();
        var maps = e.System<SharedMapSystem>();
        var physics = e.System<SharedPhysicsSystem>();
        var fixtures = e.System<FixtureSystem>();
        var map = sim.CreateMap();
        var first = maps.CreateGridEntity(map.MapId);
        var second = maps.CreateGridEntity(map.MapId);
        var xforms = e.System<SharedTransformSystem>();
        var pairs = complement ? 9000 : 1600;
        for (var i = 0; i < pairs; i++)
        {
            maps.SetTile(first, new Robust.Shared.Maths.Vector2i(i, 0), new Tile(1));
            maps.SetTile(second, new Robust.Shared.Maths.Vector2i(i, 0), new Tile(1));
        }
        xforms.SetLocalPosition(second, new Vector2(0, 10));
        const int layer = 1 << 20;
        (EntityUid Uid, PhysicsComponent Body, TransformComponent Xform, Fixture Fixture) Body(EntityUid parent, Vector2 position, bool active)
        {
            var uid = e.SpawnEntity(null, new EntityCoordinates(parent, position));
            var body = e.AddComponent<PhysicsComponent>(uid);
            physics.SetBodyType(uid, active ? BodyType.Dynamic : BodyType.Static, body: body);
            fixtures.CreateFixture(uid, "body", new Fixture(new PhysShapeCircle(.25f), layer, layer, false), body: body);
            physics.SetCanCollide(uid, true, body: body);
            if (active) physics.WakeBody(uid, body: body);
            return (uid, body, e.GetComponent<TransformComponent>(uid), e.GetComponent<FixturesComponent>(uid).Fixtures["body"]);
        }
        // A large dormant registry and active contacts, without deleting gameplay objects.
        for (var i = 0; i < 100_000; i++)
        {
            var item = e.SpawnEntity(null, new EntityCoordinates(first, new Vector2(i % 1000, 1000 + i / 1000)));
            e.AddComponent<PhysicsComponent>(item);
        }
        for (var i = 0; i < pairs / 4; i++)
        {
            var a = Body(first, new Vector2(i * 4 + .5f, .5f), true);
            for (var j = 0; j < 4; j++)
            {
                var b = Body(crossGrid ? second : first, new Vector2(i * 4 + .5f, .5f + .01f * j), false);
                physics.AddPair((a.Uid, a.Body, a.Xform), (b.Uid, b.Body, b.Xform),
                    "body", "body", a.Fixture, 0, b.Fixture, 0, a.Body, b.Body);
            }
        }
        xforms.SetLocalPosition(second, Vector2.Zero);
        Action collide = physics.CollideContacts;
        if (complement)
        {
            // Call the same coarse pass as SimulateLocalGridSubsteps, excluding
            // bodies on a distant grid. Bind once outside all measurements.
            var type = typeof(SharedPhysicsSystem).GetNestedType("SubstepScope", BindingFlags.NonPublic)!;
            var excluded = new HashSet<EntityUid>();
            for (var i = 1; i <= 3500; i++)
                excluded.Add(new EntityUid(i + 200000));
            var scope = Activator.CreateInstance(type, excluded, true, null);
            var method = typeof(SharedPhysicsSystem).GetMethod("CollideContacts",
                BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { type }, null)!;
            var args = new[] { scope };
            collide = () => method.Invoke(physics, args);
        }
        for (var pass = 0; pass < 12; pass++)
        {
            var cached = complement || (pass & 1) != 0;
            physics.CacheContactBroadphaseTransforms = cached;
            var pause = GC.GetTotalPauseDuration();
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < 100; i++) collide();
            TestContext.Progress.WriteLine("PHYSICS_CONTACT_PROFILE " + JsonSerializer.Serialize(new
            {
                crossGrid, complement, pairs, cached, pass, entities = e.EntityCount, calls = 100,
                elapsed_ms = watch.Elapsed.TotalMilliseconds,
                allocated_main_bytes = GC.GetAllocatedBytesForCurrentThread() - allocated,
                gc_pause_ms = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds,
            }));
        }
    }

    public sealed class MoveGridOnFilter : EntitySystem
    {
        public EntityUid Target, Grid;
        public bool Armed;
        public override void Initialize() => SubscribeLocalEvent<PhysicsComponent, PreventCollideEvent>(Filter);
        private void Filter(EntityUid uid, PhysicsComponent component, ref PreventCollideEvent args)
        {
            if (!Armed || uid != Target) return;
            Armed = false;
            EntityManager.System<SharedTransformSystem>().SetLocalPosition(Grid, new Vector2(100, 0));
            args.Cancelled = true;
        }
    }
}
