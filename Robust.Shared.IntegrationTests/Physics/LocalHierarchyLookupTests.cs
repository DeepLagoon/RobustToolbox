using System.Numerics;
using NUnit.Framework;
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
public sealed class LocalHierarchyLookupTests
{
    [Test]
    public void MovingFixtureUsesCurrentParentCoordinates()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var transforms = em.System<SharedTransformSystem>();
        var lookup = em.System<EntityLookupSystem>();
        var (map, _) = sim.CreateMap();
        var broadphase = em.GetComponent<BroadphaseComponent>(map);
        var ent = em.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
        var body = em.AddComponent<PhysicsComponent>(ent);
        var fixture = new Fixture(new PhysShapeCircle(.2f), 1, 1, true);
        em.System<FixtureSystem>().CreateFixture(ent, "test", fixture, body: body);
        em.System<SharedPhysicsSystem>().SetCanCollide(ent, true, body: body);
        var parent = em.SpawnEntity(null, new EntityCoordinates(map, new Vector2(4, 5)));
        transforms.SetLocalRotation(parent, Math.PI / 2);

        transforms.SetLocalPosition(ent, new Vector2(1, 2));
        Check(new Vector2(1, 2));
        transforms.SetCoordinates(ent, new EntityCoordinates(parent, Vector2.UnitX));
        Check(new Vector2(4, 6));
        transforms.SetLocalPosition(ent, Vector2.UnitY);
        Check(new Vector2(3, 5));
        transforms.SetCoordinates(ent, new EntityCoordinates(map, new Vector2(2, 3)));
        Check(new Vector2(2, 3));

        void Check(Vector2 expected)
        {
            Assert.That(Vector2.Distance(fixture.Proxies.Single().AABB.Center, expected), Is.LessThan(.0001f));
            lookup.UpdateEntityTree(ent);
            var proxy = fixture.Proxies.Single();
            Assert.That(Vector2.Distance(proxy.AABB.Center, expected), Is.LessThan(.0001f));
            Assert.That(broadphase.StaticTree.GetProxy(proxy.ProxyId), Is.SameAs(proxy));
        }
    }

    [TestCase(0f)]
    [TestCase(1000000f)]
    public void NestedFixturesStayInGridCoordinatesAcrossMovesAndReparenting(float distance)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var maps = em.System<SharedMapSystem>();
        var transforms = em.System<SharedTransformSystem>();
        var fixtures = em.System<FixtureSystem>();
        var physics = em.System<SharedPhysicsSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        var other = maps.CreateGridEntity(map.MapId);
        var tiles = new List<(Vector2i, Tile)>();
        for (var x = 0; x < 16; x++)
        for (var y = 0; y < 16; y++)
            tiles.Add((new Vector2i(x, y), new Tile(1)));
        maps.SetTiles(grid, tiles);
        maps.SetTiles(other, tiles);
        transforms.SetLocalPositionRotation(grid, new Vector2(distance, -distance), new Angle(.73));
        transforms.SetLocalPositionRotation(other, new Vector2(distance + 100, -distance), new Angle(-.41));
        var root = em.SpawnEntity(null, new EntityCoordinates(grid, new Vector2(4, 4)));
        var middle = em.SpawnEntity(null, new EntityCoordinates(root, new Vector2(1, .2f)));
        var leaf = em.SpawnEntity(null, new EntityCoordinates(middle, new Vector2(.3f, .4f)));
        var body = em.AddComponent<PhysicsComponent>(leaf);
        var fixture = new Fixture(new PhysShapeCircle(.2f), 1, 1, true);
        fixtures.CreateFixture(leaf, "test", fixture, body: body);
        physics.SetBodyType(leaf, BodyType.Dynamic, body: body);
        physics.WakeBody(leaf, body: body);
        var rootRotation = new Angle(.31);
        var middleRotation = new Angle(-.19);
        transforms.SetLocalRotation(middle, middleRotation);
        transforms.SetLocalPositionRotation(root, new Vector2(5, 6), rootRotation);
        Check(grid);
        transforms.SetLocalPositionRotation(root, new Vector2(6, 5), new Angle(-.53));
        rootRotation = new Angle(-.53);
        Check(grid);
        transforms.SetCoordinates(root, new EntityCoordinates(other, new Vector2(6, 5)));
        Check(other);

        void Check(EntityUid broadphase)
        {
            var rootTransform = em.GetComponent<TransformComponent>(root);
            var expected = rootTransform.LocalPosition + rootTransform.LocalRotation.RotateVec(new Vector2(1, .2f)) +
                (rootTransform.LocalRotation + middleRotation).RotateVec(new Vector2(.3f, .4f));
            var actual = fixture.Proxies.Single().AABB;
            Assert.That(Vector2.Distance(actual.Center, expected), Is.LessThan(.0001f));
            Assert.That(fixture.ProxyTree, Is.SameAs(em.GetComponent<BroadphaseComponent>(broadphase).DynamicTree));
            Assert.That(em.GetComponent<TransformComponent>(leaf).Broadphase!.Value.Uid, Is.EqualTo(broadphase));
        }
    }
}
