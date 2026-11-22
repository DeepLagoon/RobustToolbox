using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Server.Physics;

[TestFixture]
public sealed class GridFixtureBoundsCacheTests
{
    private sealed class CountingShape : IPhysShape
    {
        public readonly PolygonShape Polygon = new();
        public int Calls;
        public int ChildCount => 2;
        public float Radius { get; set; }
        public ShapeType ShapeType => ShapeType.Polygon;
        public bool Equals(IPhysShape? other) => ReferenceEquals(this, other);

        public CountingShape() => Polygon.SetAsBox(1, 2);

        public Box2 ComputeAABB(Transform transform, int childIndex)
        {
            Calls++;
            return Polygon.ComputeAABB(transform, 0).Translated(new Vector2(childIndex * 10, 0));
        }
    }

    [Test]
    public void RepeatedFirstChildQueriesComputeOnceWithoutAllocations()
    {
        var shape = new CountingShape();
        var cache = new GridFixtureBoundsCache();
        var transform = new Transform(new Vector2(3, 4), .25f);
        var expected = shape.Polygon.ComputeAABB(transform, 0);
        Assert.That(cache.GetBounds(shape, transform, 0), Is.EqualTo(expected));
        // Warm the helper before checking the hot path, without an engine or players.
        for (var i = 0; i < 32; i++) cache.GetBounds(shape, transform, 0);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var checksum = 0f;
        for (var i = 0; i < 1000; i++) checksum += cache.GetBounds(shape, transform, 0).Left;
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.That(checksum, Is.Not.Zero);
        Assert.That(shape.Calls, Is.EqualTo(1), "AABB evaluation must not repeat for each opposing fixture.");
        Assert.That(allocated, Is.Zero);
    }

    [Test]
    public void TransformShapeAndCallbackInvalidationRefreshTheBounds()
    {
        var shape = new CountingShape();
        var cache = new GridFixtureBoundsCache();
        cache.GetBounds(shape, Transform.Empty, 0);
        var moved = new Transform(new Vector2(3, 4), .5f);
        Assert.That(cache.GetBounds(shape, moved, 0), Is.EqualTo(shape.Polygon.ComputeAABB(moved, 0)));
        Assert.That(shape.Calls, Is.EqualTo(2));
        // A collision callback can edit an existing shape without replacing its object.
        cache.Invalidate();
        shape.Polygon.SetAsBox(4, 1);
        Assert.That(cache.GetBounds(shape, moved, 0), Is.EqualTo(shape.Polygon.ComputeAABB(moved, 0)));
        Assert.That(shape.Calls, Is.EqualTo(3));
        var replacement = new CountingShape();
        cache.GetBounds(replacement, moved, 0);
        Assert.That(replacement.Calls, Is.EqualTo(1));
    }

    [Test]
    public void OtherChildrenRetainTheirIndependentBounds()
    {
        var shape = new CountingShape();
        var cache = new GridFixtureBoundsCache();
        var first = cache.GetBounds(shape, Transform.Empty, 0);
        Assert.That(cache.GetBounds(shape, Transform.Empty, 1), Is.EqualTo(first.Translated(new Vector2(10, 0))));
        cache.GetBounds(shape, Transform.Empty, 1);
        cache.GetBounds(shape, Transform.Empty, 0);
        Assert.That(shape.Calls, Is.EqualTo(3));
    }

    [Test]
    public void TwoGridContactsSurviveRotationAndFixtureRebuild()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var maps = em.System<SharedMapSystem>();
        var physics = em.System<SharedPhysicsSystem>();
        var transforms = em.System<SharedTransformSystem>();
        var (_, mapId) = sim.CreateMap();
        var first = maps.CreateGridEntity(mapId);
        var second = maps.CreateGridEntity(mapId);
        maps.SetTile(first, Vector2i.Zero, new Tile(1));
        maps.SetTile(second, Vector2i.Zero, new Tile(1));
        physics.SetBodyType(first, BodyType.Dynamic);
        physics.SetBodyType(second, BodyType.Dynamic);
        transforms.SetLocalPosition(second, new Vector2(.9f, 0));
        physics.SetLinearVelocity(first, new Vector2(.1f, 0));
        physics.Update(1f / 30);
        Assert.That(em.GetComponent<PhysicsComponent>(first).Contacts.Count, Is.GreaterThan(0));
        transforms.SetLocalRotation(second, new Angle(.2));
        transforms.SetLocalPosition(second, new Vector2(.9f, 0));
        maps.SetTile(first, new Vector2i(1, 0), new Tile(1));
        physics.SetLinearVelocity(first, new Vector2(.1f, 0));
        physics.Update(1f / 30);
        Assert.That(em.GetComponent<PhysicsComponent>(first).Contacts.Count, Is.GreaterThan(0));
        // Move apart: a new pass must not retain geometry from the previous one.
        transforms.SetLocalPosition(second, new Vector2(10, 0));
        physics.Update(1f / 30);
        Assert.That(em.GetComponent<PhysicsComponent>(first).Contacts.Any(c => c.IsTouching), Is.False);
    }
}
