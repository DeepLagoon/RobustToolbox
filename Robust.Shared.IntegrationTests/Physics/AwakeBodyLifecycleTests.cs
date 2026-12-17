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
public sealed class AwakeBodyLifecycleTests
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void RemovingBodyAfterInitReleasesAwakeEntry(bool start, bool removeComponent)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var physics = em.System<SharedPhysicsSystem>();
        var (_, map) = sim.CreateMap();
        var before = physics.AwakeBodies.ToHashSet();
        var uid = em.CreateEntityUninitialized(null, new MapCoordinates(Vector2.Zero, map));
        var fixtures = em.AddComponent<FixturesComponent>(uid);
        fixtures.Fixtures.Add("body", new Fixture(new PhysShapeCircle(.25f), 1, 1, true));
        var body = em.AddComponent<PhysicsComponent>(uid);
        // Match deserialization before ComponentInit. SetBodyType would run wake logic itself.
#pragma warning disable RA0002
        body.BodyType = BodyType.Dynamic;
#pragma warning restore RA0002
        em.InitializeEntity(uid);
        if (start)
            em.StartEntity(uid);

        Assert.That(physics.AwakeBodies.Any(e => e.Owner == uid), Is.True);
        if (removeComponent)
            em.RemoveComponent<PhysicsComponent>(uid);
        else
            em.DeleteEntity(uid);

        Assert.That(body.Deleted, Is.True);
        Assert.That(physics.AwakeBodies.SetEquals(before), Is.True);
    }
}
