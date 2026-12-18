using System.Collections.Generic;
using System.Linq;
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
public sealed class MovedGridContactsTests
{
    [TestCase(8, false), TestCase(160, false), TestCase(160, true)]
    public void CompareOrderedGridCandidates(int gridCount, bool disjoint)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();

        var em = sim.Resolve<IEntityManager>();
        var maps = em.System<SharedMapSystem>();
        var transforms = em.System<SharedTransformSystem>();
        var fixtures = em.System<FixtureSystem>();
        var physics = em.System<SharedPhysicsSystem>();
        var broadphase = em.System<SharedBroadphaseSystem>();
        var map = sim.CreateMap();
        var grids = new HashSet<EntityUid>();
        var excluded = new List<FixtureProxy>();
        // Create map-owned fixtures/sundries before inserting grids. Adjacent grids overlap
        // in pairs, so a change to either deduplication or traversal order is observable.
        for (var i = 0; i < gridCount * 8; i++)
        {
            var x = i / 16 * 3f + ((i % 16) switch { 0 or 1 => -.075f, 4 or 5 => 1.075f, _ => .2f });
            var y = (i % 16) * .03f;
            var uid = em.SpawnEntity(null, new EntityCoordinates(map.Uid, new Vector2(x, y)));
            em.GetComponent<TransformComponent>(uid).GridTraversal = false;
            if (i % 4 == 0)
                continue;
            var body = em.AddComponent<PhysicsComponent>(uid);
            var fixture = new Fixture(new PhysShapeCircle(.1f), 1, 1, true);
            if ((i & 1) != 0)
                physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            Assert.That(fixtures.CreateFixture(uid, "test", fixture, body: body), Is.True);
            physics.SetCanCollide(uid, true, body: body);
            Assert.That(fixture.ProxyCount, Is.EqualTo(1), "Each collision-enabled map fixture must have a proxy.");
            if (i % 5 == 0)
                excluded.AddRange(fixture.Proxies);
        }
        for (var i = 0; i < gridCount; i++)
        {
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(disjoint ? i * 1.5f : i / 2 * 3f + i % 2 * .05f, 0));
            grids.Add(grid);
        }
        physics.MoveBuffer.Clear();
        physics.MoveBuffer.UnionWith(excluded);

        AssertMatchesSingleGridQueries(broadphase, grids, excluded);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void DenseSecondGridPreservesOrderWhenEitherListFills(bool sundries, bool staticTree)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var maps = em.System<SharedMapSystem>();
        var transforms = em.System<SharedTransformSystem>();
        var broadphase = em.System<SharedBroadphaseSystem>();
        var map = sim.CreateMap();
        var grids = new HashSet<EntityUid>();
        var first = maps.CreateGridEntity(map.MapId);
        maps.SetTile(first, Vector2i.Zero, new Tile(1));
        grids.Add(first);
        var bounds = first.Comp.LocalAABB;
        var step = bounds.Width * .2f;
        for (int i = 1; i < 32; i++)
        {
            var grid = maps.CreateGridEntity(map.MapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            transforms.SetLocalPosition(grid, new Vector2(i == 1 ? step : i * (bounds.Width + 2), 0));
            grids.Add(grid);
        }

        // These tree leaves have real bounds in the second grid's exclusive
        // strip. The raw tree traversal must give the same answer when it
        // abandons the merge midway through the dynamic OR static tree.
        var trees = em.GetComponent<BroadphaseComponent>(map.Uid);
        var x = bounds.Right + step * .5f;
        var y = bounds.Bottom + bounds.Height * .5f;
        var leaf = new Box2(x, y, x, y);
        var proxyTree = staticTree ? trees.StaticTree : trees.DynamicTree;
        var sundryTree = staticTree ? trees.StaticSundriesTree : trees.SundriesTree;
        var fixture = new Fixture(new PhysShapeCircle(.1f), 1, 1, true);
        var body = em.GetComponent<PhysicsComponent>(first);
        var xform = em.GetComponent<TransformComponent>(first);
        for (int i = 0; i < 1025; i++)
        {
            if (sundries)
                sundryTree.Add(new EntityUid(100000 + i), leaf);
            else
            {
                var proxy = new FixtureProxy(first, body, xform, leaf, "dense", fixture, 0);
                proxyTree.AddProxy(ref proxy);
            }
        }
        // A shared candidate and an edge-touching first-only candidate cover
        // ordering of the first grid's prefix and Box2's inclusive boundary.
        var shared = bounds.Center;
        var firstOnly = new Vector2(bounds.Left, y);
        foreach (var point in new[] { shared, firstOnly })
        {
            var box = new Box2(point, point);
            var proxy = new FixtureProxy(first, body, xform, box, "edge", fixture, 0);
            trees.DynamicTree.AddProxy(ref proxy);
            trees.SundriesTree.Add(new EntityUid(point == shared ? 200000 : 200001), box);
        }

        em.System<SharedPhysicsSystem>().MoveBuffer.Clear();
        var firstGrid = broadphase.CollectGridContacts(new HashSet<EntityUid> { first.Owner });
        var firstCount = sundries ? firstGrid.Sundries.Count : firstGrid.Proxies.Count;
        var secondGrid = broadphase.CollectGridContacts(new HashSet<EntityUid> { grids.ElementAt(1) });
        var secondCount = sundries ? secondGrid.Sundries.Count : secondGrid.Proxies.Count;
        Assert.That(secondCount - firstCount, Is.GreaterThanOrEqualTo(1024));
        AssertMatchesSingleGridQueries(broadphase, grids, []);
        AssertMatchesSingleGridQueries(broadphase, grids.Reverse().ToHashSet(), []);
    }

    private static void AssertMatchesSingleGridQueries(SharedBroadphaseSystem broadphase,
        HashSet<EntityUid> grids, IReadOnlyCollection<FixtureProxy> excluded)
    {
        // A single-grid call uses the original traversal. Union the reference
        // candidates in grid order and compare the entire ordered result.
        var expectedProxies = new HashSet<FixtureProxy>();
        var expectedSundries = new HashSet<EntityUid>();
        var single = new HashSet<EntityUid>();
        foreach (var grid in grids)
        {
            single.Clear();
            single.Add(grid);
            var expected = broadphase.CollectGridContacts(single);
            expectedProxies.UnionWith(expected.Proxies);
            expectedSundries.UnionWith(expected.Sundries);
        }

        Assert.That(expectedProxies, Is.Not.Empty);
        Assert.That(expectedSundries, Is.Not.Empty);
        Assert.That(expectedProxies.Intersect(excluded), Is.Empty);
        var actual = broadphase.CollectGridContacts(grids);
        Assert.That(actual.Proxies.ToArray(), Is.EqualTo(expectedProxies.ToArray()));
        Assert.That(actual.Sundries.ToArray(), Is.EqualTo(expectedSundries.ToArray()));
    }
}
