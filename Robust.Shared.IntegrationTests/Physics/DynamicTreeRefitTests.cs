using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Physics;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class DynamicTreeRefitTests
{
    private sealed class Item(int id, Box2 bounds)
    {
        public readonly int Id = id;
        public Box2 Bounds = bounds;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RefitPreservesExactAndApproximateQueriesThroughMovesAndRemoval(bool update)
    {
        var random = new Random(221);
        var tree = new DynamicTree<Item>(static (in Item item) => item.Bounds, capacity: 16);
        var items = Enumerable.Range(0, 256).Select(i => new Item(i, Box(random))).ToArray();
        var live = new HashSet<Item>();
        foreach (var item in items) { tree.Add(item); live.Add(item); }
        for (var step = 0; step < 4096; step++)
        {
            var item = items[random.Next(items.Length)];
            if (step % 19 == 0)
            {
                Assert.That(tree.Remove(item), Is.EqualTo(live.Remove(item)));
            }
            else
            {
                // Include long teleports, small coherent movement, and identical bounds.
                if (step % 13 == 0) item.Bounds = Box(random);
                else if (step % 7 != 0) item.Bounds = item.Bounds.Translated(new Vector2(.125f, -.0625f));
                if (update)
                {
                    Assert.That(tree.Update(item), Is.EqualTo(live.Contains(item)));
                    if (!live.Contains(item)) { tree.Add(item); live.Add(item); }
                }
                else { tree.AddOrUpdate(item); live.Add(item); }
                Assert.That(tree.GetNodeBounds(item), Is.EqualTo(item.Bounds));
            }
            if (step % 16 != 0) continue;
            var region = Box(random).Enlarged(4);
            var point = region.Center;
            var ray = new Ray(point, Vector2.Normalize(new Vector2(1, .37f)));
            foreach (var approximate in new[] { false, true })
            {
                Assert.That(tree.QueryAabb(region, approximate), Is.EquivalentTo(live.Where(i => i.Bounds.Intersects(region))));
                Assert.That(tree.QueryPoint(point, approximate), Is.EquivalentTo(live.Where(i => i.Bounds.Contains(point))));
                var hits = new HashSet<Item>();
                tree.QueryRay((in Item hit, in Vector2 position, float distance) => { hits.Add(hit); return true; }, ray, approximate);
                Assert.That(hits, Is.EquivalentTo(live.Where(i => ray.Intersects(i.Bounds, out _, out _))));
            }
            Assert.That(tree.Count, Is.EqualTo(live.Count));
        }
        tree.Clear();
        Assert.That(tree.Count, Is.Zero);
        Assert.That(tree.QueryAabb(new Box2(-1000, -1000, 1000, 1000)), Is.Empty);
    }

    [Test]
    public void InvalidBoundsCanBeRemovedAndRestoredWithoutLosingTheirLookup()
    {
        var tree = new DynamicTree<Item>(static (in Item item) => item.Bounds);
        var item = new Item(1, new Box2(0, 0, 1, 1));
        tree.Add(item);
        item.Bounds = new Box2(float.NaN, 0, 1, 1);
        Assert.That(tree.Update(item), Is.True);
        Assert.That(tree.Count, Is.EqualTo(1));
        Assert.That(tree.QueryPoint(Vector2.One), Is.Empty);
        Assert.That(tree.Update(item), Is.False);
        tree.AddOrUpdate(item);
        item.Bounds = new Box2(4, 4, 5, 5);
        Assert.That(tree.Update(item), Is.True);
        Assert.That(tree.QueryPoint(new Vector2(4.5f)), Is.EquivalentTo(new[] { item }));
        tree.AddOrUpdate(item);
        Assert.That(tree.Remove(item), Is.True);
        Assert.That(tree.Remove(item), Is.False);
    }

    [Test]
    public void CoherentMotionMeasuresRefitAgainstTheSameTreeWithForcedReinsertion()
    {
        const int count = 2048;
        const int frames = 64;
        var samples = new List<object>();
        for (var round = 0; round < 6; round++)
        foreach (var refit in round % 2 == 0 ? new[] { false, true } : new[] { true, false })
        {
            var tree = new DynamicTree<Item>(static (in Item item) => item.Bounds, capacity: count * 2);
            var items = Enumerable.Range(0, count).Select(i => new Item(i,
                new Box2(i % 64, i / 64, i % 64 + .75f, i / 64 + .75f))).ToArray();
            foreach (var item in items) tree.Add(item);
            var proxies = new DynamicTree.Proxy[count];
            tree._b2Tree.Query(proxy => { proxies[tree._b2Tree.GetUserData(proxy)!.Id] = proxy; return true; },
                new Box2(-1, -1, 128, 128));
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            for (var frame = 0; frame < frames; frame++)
            foreach (var item in items)
            {
                item.Bounds = item.Bounds.Translated(new Vector2(.025f, -.0125f));
                if (refit) tree.AddOrUpdate(item);
                else tree._b2Tree.MoveProxy(proxies[item.Id], item.Bounds);
            }
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            samples.Add(new { round, refit, updates = count * frames, elapsedMs = elapsed,
                allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocated, tree.Height, tree.AreaRatio });
            Assert.That(tree.QueryAabb(new Box2(-10, -10, 128, 128)).Count(), Is.EqualTo(count));
        }
        File.WriteAllText(Path.Combine(TestContext.CurrentContext.WorkDirectory, "dynamic-tree-refit-samples.json"), JsonSerializer.Serialize(samples));
    }

    private static Box2 Box(Random random)
    {
        var x = random.NextSingle() * 64 - 32;
        var y = random.NextSingle() * 64 - 32;
        return new Box2(x, y, x + .1f + random.NextSingle() * 3, y + .1f + random.NextSingle() * 3);
    }
}
