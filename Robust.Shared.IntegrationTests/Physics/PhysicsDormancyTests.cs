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
