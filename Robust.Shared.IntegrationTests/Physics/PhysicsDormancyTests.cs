using System.Numerics;
using NUnit.Framework;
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
public sealed class PhysicsDormancyTests
{
    [Test]
    public void SensorsDoNotMakeMovingBodiesEligibleForDormancy()
    {
        var simulation = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = simulation.Resolve<IEntityManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        physics.SetGravity(Vector2.Zero);
        var fixtures = entities.System<FixtureSystem>();
        var map = simulation.CreateMap();
        var movers = new (TransformComponent Transform, PhysicsComponent Body)[96];
        for (var i = 0; i < movers.Length; i++)
        {
            var position = new Vector2(0, 2 * i);
            var sensor = entities.SpawnEntity(null, new MapCoordinates(position, map.MapId));
            var floor = entities.AddComponent<PhysicsComponent>(sensor);
            physics.SetBodyType(sensor, BodyType.Static, body: floor);
            var trigger = new Fixture(new PhysShapeCircle(.5f), 1, 1, false);
            fixtures.CreateFixture(sensor, "sensor", trigger, body: floor);
            physics.SetCanCollide(sensor, true, body: floor);
            var uid = entities.SpawnEntity(null, new MapCoordinates(position, map.MapId));
            var body = entities.AddComponent<PhysicsComponent>(uid);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            var mover = new Fixture(new PhysShapeCircle(.25f), 1, 1, true);
            fixtures.CreateFixture(uid, "body", mover, body: body);
            physics.SetCanCollide(uid, true, body: body);
            physics.AddPair("body", "sensor", mover.Proxies[0], trigger.Proxies[0]);
            physics.SetLinearDamping(uid, body, 0);
            physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
            movers[i] = (entities.GetComponent<TransformComponent>(uid), body);
        }
        physics.CollideContacts();
        physics.DormantBodyPredicate = _ => true;
        const float dt = 1f / 30;
        for (var tick = 1; tick <= 8; tick++)
        {
            physics.Step(dt, false);
            foreach (var (transform, body) in movers)
            {
                Assert.That(body.ContactCount, Is.EqualTo(1));
                Assert.That(body.LinearVelocity, Is.EqualTo(Vector2.UnitX));
                Assert.That(transform.LocalPosition.X, Is.EqualTo(tick * dt).Within(.00001));
            }
        }
    }

    [Test]
    public void DormancyRetainsVelocityResumesWithoutCatchupAndAppliedForceOverridesIt()
    {
        var simulation = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = simulation.Resolve<IEntityManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        physics.SetGravity(Vector2.Zero);
        var fixtures = entities.System<FixtureSystem>();
        var map = simulation.CreateMap();
        var uid = entities.SpawnEntity(null, new MapCoordinates(Vector2.Zero, map.MapId));
        var body = entities.AddComponent<PhysicsComponent>(uid);
        fixtures.CreateFixture(uid, "body", new Fixture(new PhysShapeCircle(.25f), 1, 1, true), body: body);
        physics.SetBodyType(uid, BodyType.Dynamic, body: body);
        physics.SetSleepingAllowed(uid, body, false);
        physics.SetLinearDamping(uid, body, 0);
        physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
        var transform = entities.GetComponent<TransformComponent>(uid);
        const float dt = 1f / 64;
        var previous = physics.DormantBodyPredicate;
        try
        {
            physics.DormantBodyPredicate = entity => entity.Owner == uid;
            for (var i = 0; i < 10; i++) physics.Step(dt, false);
            Assert.That(transform.LocalPosition, Is.EqualTo(Vector2.Zero));
            Assert.That(body.LinearVelocity, Is.EqualTo(Vector2.UnitX));
            Assert.That(body.Awake, Is.True);
            physics.DormantBodyPredicate = null;
            physics.Step(dt, false);
            Assert.That(transform.LocalPosition.X, Is.EqualTo(dt).Within(.00001));
            physics.DormantBodyPredicate = entity => entity.Owner == uid;
            physics.ApplyForce(uid, Vector2.UnitX, body: body);
            physics.Step(dt, false);
            Assert.That(transform.LocalPosition.X, Is.GreaterThan(dt));
        }
        finally { physics.DormantBodyPredicate = previous; }
    }
}
