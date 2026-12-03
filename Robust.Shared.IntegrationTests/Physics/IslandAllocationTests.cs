using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class IslandAllocationTests
{
    [TestCase(257, false)]
    [TestCase(1025, false)]
    [TestCase(257, true)]
    public void FreeBodyBatchesPreserveMotionAndMoveEventOrder(int count, bool sleepFirstBody)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        physics.SetGravity(Vector2.Zero);
        var fixtures = entities.System<FixtureSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        if (sleepFirstBody)
        {
            var cfg = sim.Resolve<IConfigurationManager>();
            cfg.SetCVar(CVars.SleepAllowed, true);
            cfg.SetCVar(CVars.TimeToSleep, .001f);
        }
        var bodies = new List<EntityUid>();
        for (var i = 0; i < count; i++)
        {
            var uid = entities.SpawnEntity(null, new MapCoordinates(new Vector2(i * 4, 0), map.MapId));
            var body = entities.AddComponent<PhysicsComponent>(uid);
            fixtures.CreateFixture(uid, "body", new Fixture(new PhysShapeCircle(.25f), 1, 1, true), body: body);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetFixedRotation(uid, false, body: body);
            physics.SetSleepingAllowed(uid, body, sleepFirstBody);
            physics.SetLinearDamping(uid, body, 0);
            physics.SetAngularDamping(uid, body, 0);
            if (!sleepFirstBody || i != 0)
            {
                physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
                physics.SetAngularVelocity(uid, .5f, body: body);
            }
            physics.WakeBody(uid, body: body);
            bodies.Add(uid);
        }

        var members = bodies.ToHashSet();
        var moves = new List<EntityUid>();
        var currentStep = 0;
        var checkedSleepOrder = false;
        var field = typeof(SharedPhysicsSystem).GetField("_islands", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var rangesField = typeof(SharedPhysicsSystem).GetField("_islandSolveRanges", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var previousDiagnostic = physics.DiagnosticTiming;
        var checkedBatches = 0;
        physics.DiagnosticTiming = (phase, _, _) =>
        {
            if (phase != "physics.island_jobs_and_wait") return;
            var islands = (IList)field.GetValue(physics)!;
            Assert.That(islands.Count, Is.GreaterThan(1), "Free bodies must be available to multiple solver workers.");
            var actual = new List<EntityUid>();
            foreach (var island in islands)
            {
                var type = island!.GetType();
                Assert.That(type.GetField("LoneIsland")!.GetValue(island), Is.True);
                var batch = (List<Entity<PhysicsComponent, TransformComponent>>)type.GetField("Bodies")!.GetValue(island)!;
                Assert.That(batch.Count, Is.InRange(1, 128));
                actual.AddRange(batch.Select(b => b.Owner));
            }
            Assert.That(actual, Is.EqualTo(physics.AwakeBodies.Where(b => members.Contains(b.Owner)).Select(b => b.Owner)),
                "Splitting may not reorder the bodies whose events will be delivered.");
            var ranges = (List<(int Start, int End)>)rangesField.GetValue(physics)!;
            Assert.That(ranges.Count, Is.GreaterThan(1));
            Assert.That(ranges[0].Start, Is.Zero);
            Assert.That(ranges[^1].End, Is.EqualTo(islands.Count));
            for (var i = 1; i < ranges.Count; i++)
                Assert.That(ranges[i].Start, Is.EqualTo(ranges[i - 1].End));
            checkedBatches++;
        };
        void OnMove(ref MoveEvent ev)
        {
            if (members.Contains(ev.Sender)) moves.Add(ev.Sender);
            if (sleepFirstBody && currentStep == 1 && ev.Sender == bodies[^1])
            {
                Assert.That(entities.GetComponent<PhysicsComponent>(bodies[0]).Awake, Is.True,
                    "The old lone island applied every move before putting its first body to sleep.");
                checkedSleepOrder = true;
            }
        }
        transforms.OnGlobalMoveEvent += OnMove;
        const float dt = 1f / 64; // Binary-exact displacement, including at the far end of this map.
        try
        {
            for (var step = 1; step <= 8; step++)
            {
                currentStep = step;
                var expectedOrder = physics.AwakeBodies
                    .Where(b => members.Contains(b.Owner) && (!sleepFirstBody || b.Owner != bodies[0]))
                    .Select(b => b.Owner).ToArray();
                moves.Clear();
                physics.Step(dt, false);
                Assert.That(moves, Is.EqualTo(expectedOrder));
                for (var i = 0; i < count; i++)
                {
                    var xform = entities.GetComponent<TransformComponent>(bodies[i]);
                    var displacement = sleepFirstBody && i == 0 ? 0f : step * dt;
                    Assert.That(xform.LocalPosition.X, Is.EqualTo(i * 4 + displacement).Within(.0001f));
                    Assert.That(xform.LocalPosition.Y, Is.Zero.Within(.0001f));
                    Assert.That(xform.LocalRotation.Theta, Is.EqualTo(displacement * .5f).Within(.00001));
                }
                if (sleepFirstBody)
                    Assert.That(entities.GetComponent<PhysicsComponent>(bodies[0]).Awake, Is.False);
            }
            Assert.That(checkedBatches, Is.EqualTo(8));
            if (sleepFirstBody) Assert.That(checkedSleepOrder, Is.True);
        }
        finally
        {
            transforms.OnGlobalMoveEvent -= OnMove;
            physics.DiagnosticTiming = previousDiagnostic;
        }
    }

    [Test]
    public void IsolatedAwakeBodiesReuseIslandStorage()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        var fixtures = entities.System<FixtureSystem>();
        var map = sim.CreateMap();

        // Bodies on separate islands are merged into the solver's lone island.
        // They must not require three fresh lists per body on every substep.
        const int count = 256;
        for (var i = 0; i < count; i++)
        {
            var uid = entities.SpawnEntity(null, new MapCoordinates(new Vector2(i * 4, 0), map.MapId));
            var body = entities.AddComponent<PhysicsComponent>(uid);
            fixtures.CreateFixture(uid, "body", new Fixture(new PhysShapeCircle(0.25f), 1, 1, true), body: body);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetSleepingAllowed(uid, body, false);
            physics.WakeBody(uid, body: body);
        }

        for (var i = 0; i < 8; i++)
            physics.Step(1f / 60, false);

        const int steps = 16;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < steps; i++)
            physics.Step(1f / 60, false);
        var bytesPerStep = (GC.GetAllocatedBytesForCurrentThread() - before) / steps;
        TestContext.Out.WriteLine($"Allocated bytes per warmed step: {bytesPerStep}");

        Assert.That(bytesPerStep, Is.LessThan(32_768),
            "Warmed isolated bodies must reuse island lists rather than allocate per body and substep.");
    }
}
