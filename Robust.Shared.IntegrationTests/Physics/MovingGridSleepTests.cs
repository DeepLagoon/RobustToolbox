using System.Numerics;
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
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class MovingGridSleepTests
{
    [TestCase(false, false), TestCase(true, false), TestCase(false, true), TestCase(true, true)]
    public void RestingCargoSleepsDuringFlightAndWakesForAnImpulse(bool rotating, bool collisionWake)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var e = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.SleepAllowed, true);
        cfg.SetCVar(CVars.TimeToSleep, .2f);
        var maps = e.System<SharedMapSystem>();
        var physics = e.System<SharedPhysicsSystem>();
        var fixtures = e.System<FixtureSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        for (var x = 0; x < 4; x++)
        for (var y = 0; y < 4; y++)
            maps.SetTile(grid, new Vector2i(x, y), new Tile(1));
        physics.SetBodyType(grid, BodyType.Dynamic);
        physics.SetSleepingAllowed(grid, e.GetComponent<PhysicsComponent>(grid), false);
        var item = e.SpawnEntity(null, new EntityCoordinates(grid, new Vector2(1.5f, 1.5f)));
        var body = e.AddComponent<PhysicsComponent>(item);
        physics.SetBodyType(item, BodyType.Dynamic, body: body);
        fixtures.CreateFixture(item, "cargo", new Fixture(new PhysShapeCircle(.15f), 1 << 20, 1 << 20, true), body: body);
        physics.SetSleepingAllowed(item, body, true);
        physics.SetCanCollide(item, true, body: body);
        if (collisionWake) e.AddComponent<CollisionWakeComponent>(item);
        physics.WakeBody(item, body: body);
        physics.SetLinearVelocity(grid, new Vector2(5, 0));
        if (rotating) physics.SetAngularVelocity(grid, .5f);
        var xform = e.GetComponent<TransformComponent>(item);
        var local = xform.LocalPosition;
        for (var i = 0; i < 60; i++) physics.Update(1f / 30);
        Assert.Multiple(() =>
        {
            Assert.That(body.Awake, Is.False, "Moving the parent must not keep resting cargo awake.");
            Assert.That(body.LinearVelocity, Is.EqualTo(Vector2.Zero));
            Assert.That(xform.ParentUid, Is.EqualTo(grid.Owner));
            Assert.That(Vector2.Distance(xform.LocalPosition, local), Is.LessThan(.001f));
            Assert.That(e.GetComponent<TransformComponent>(grid).LocalPosition.Length(), Is.GreaterThan(5));
        });
        physics.ApplyLinearImpulse(item, Vector2.UnitX, body: body);
        Assert.That(body.Awake, Is.True, "An external impulse must still wake sleeping cargo.");
        Assert.That(body.CanCollide, Is.True);
    }
}
