using System.Numerics;
using NUnit.Framework;
using Robust.Shared.Maths;
using Robust.Shared.Physics;

namespace Robust.Shared.Tests.Physics
{
    [TestFixture]
    [TestOf(typeof(B2DynamicTree<>))]
    internal sealed class B2DynamicTree_Test
    {
        [TestCase(1025)]
        [TestCase(1026)]
        [TestCase(4096)]
        public void RebuildPreservesAllCoincidentProxies(int count)
        {
            var tree = new B2DynamicTree<int>();
            var box = new Box2(-1, -1, 1, 1);
            for (var i = 0; i < count; i++)
                tree.CreateProxy(box, 1u << (i % 2), i);

            void Check()
            {
                var visited = new HashSet<int>();
                tree.Query(box, uint.MaxValue, (_, value) => visited.Add(value));
                Assert.That(visited, Is.EquivalentTo(Enumerable.Range(0, count)));
                visited.Clear();
                tree.Query(box, 1, (_, value) => visited.Add(value));
                Assert.That(visited, Is.EquivalentTo(Enumerable.Range(0, count).Where(i => i % 2 == 0)));
            }

            Check();
            Assert.That(tree.Rebuild(true), Is.EqualTo(count));
            Check();
            tree.Rebuild(false);
            Check();
        }

        private static Box2[] aabbs1 =
        {
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            new(-3, 3, -3, 3), // point off to the bottom left
            new(-3, -3, -3, -3), // point off to the top left
            new(3, 3, 3, 3), // point off to the bottom right
            new(3, -3, 3, -3), // point off to the top right
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(1), //2x2 square
            ((Box2) default).Enlarged(2), //4x4 square
            ((Box2) default).Enlarged(3), //6x6 square
            new(-3, 3, -3, 3), // point off to the bottom left
            new(-3, -3, -3, -3), // point off to the top left
            new(3, 3, 3, 3), // point off to the bottom right
            new(3, -3, 3, -3), // point off to the top right
        };

        [Test]
        public void RefitProxyKeepsExactLeafBounds()
        {
            var tree = new B2DynamicTree<int>();
            tree.CreateProxy(new Box2(-2, -2, 2, 2), uint.MaxValue, 0);
            var leaf = tree.CreateProxy(new Box2(-1, -1, 0, 0), uint.MaxValue, 1);
            Assert.That(tree.TryRefitProxy(leaf, new Box2(0, 0, 1, 1)), Is.True);

            var found = new List<int>();
            void Query(Vector2 point)
            {
                found.Clear();
                tree.Query(proxy =>
                {
                    found.Add(tree.GetUserData(proxy));
                    return true;
                }, Box2.CenteredAround(point, new Vector2(0.1f)));
            }

            Query(new Vector2(-0.5f));
            Assert.That(found, Is.EqualTo(new[] { 0 }));
            Query(new Vector2(0.5f));
            Assert.That(found, Is.EquivalentTo(new[] { 0, 1 }));
            Assert.That(tree.TryRefitProxy(leaf, new Box2(10, 10, 11, 11)), Is.False);
            tree.Rebuild(true);
            Query(new Vector2(0.5f));
            Assert.That(found, Is.EquivalentTo(new[] { 0, 1 }));
        }

        [Test]
        public void LimitedRefitIsOptInAndChecksEachEdge()
        {
            var tree = new B2DynamicTree<int>();
            tree.CreateProxy(new Box2(-4, -4, -2, -2), uint.MaxValue, 0);
            var id = tree.CreateProxy(new Box2(-1, -1, 0, 0), uint.MaxValue, 1);
            var moved = new Box2(-1, -1, .35f, .35f);
            Assert.That(tree.TryRefitProxy(id, moved), Is.False);
            Assert.That(tree.TryRefitProxy(id, new Box2(-1, -1, MathF.BitIncrement(.35f), 0), .35f), Is.False);
            Assert.That(tree.TryRefitProxy(id, new Box2(-1, -1, 0, .36f), .35f), Is.False);
            Assert.That(tree.TryRefitProxy(id, moved, .35f), Is.True);

            var hits = 0;
            tree.Query(proxy =>
            {
                if (proxy == id)
                    hits++;
                return true;
            }, new Box2(.3f, .3f, .34f, .34f));
            Assert.That(hits, Is.EqualTo(1));
        }

        [Test]
        public void RefitQueriesMatchBruteForceAfterRepeatedDirectionChanges()
        {
            var tree = new B2DynamicTree<int>();
            var ids = new DynamicTree.Proxy[64];
            var boxes = new Box2[ids.Length];
            for (var i = 0; i < ids.Length; i++)
            {
                boxes[i] = Box2.UnitCentered.Translated(new Vector2(i % 8, i / 8));
                ids[i] = tree.CreateProxy(boxes[i], uint.MaxValue, i);
            }

            var hits = new HashSet<int>();
            for (var tick = 0; tick < 240; tick++)
            {
                for (var i = 0; i < ids.Length; i++)
                {
                    var angle = i * 1.7f + tick / 12 * .9f;
                    var delta = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * .32f;
                    boxes[i] = boxes[i].Translated(delta);
                    Assert.That(tree.TryRefitProxy(ids[i], boxes[i], .35f), Is.True);
                }

                var query = boxes[tick % ids.Length].Enlarged(1.25f);
                hits.Clear();
                tree.Query(proxy =>
                {
                    hits.Add(tree.GetUserData(proxy));
                    return true;
                }, query);
                for (var i = 0; i < ids.Length; i++)
                    Assert.That(hits.Contains(i), Is.EqualTo(query.Intersects(boxes[i])));
            }
        }

        [Test]
        public void ReinsertionKeepsScalarCostTieBreakingAndQueryOrder()
        {
            var tree = new B2DynamicTree<int>();
            var left = Box2.UnitCentered.Translated(new Vector2(-2, 0));
            var right = Box2.UnitCentered.Translated(new Vector2(2, 0));
            tree.CreateProxy(left, uint.MaxValue, 0);
            tree.CreateProxy(right, uint.MaxValue, 1);
            // Start on the left to avoid rotating the root on a tie during initial insertion.
            var moving = tree.CreateProxy(left, uint.MaxValue, 2);

            // The new box stays within the root. Equal costs must prefer the first child.
            foreach (var x in new[] { -1f, 0f, 1f, MathF.BitIncrement(.5f) - .5f, -.000001f })
            {
                var bounds = Box2.UnitCentered.Translated(new Vector2(x, 0));
                var preferLeft = Box2.UnionPerimeter(left, bounds) <= Box2.UnionPerimeter(right, bounds);
                tree.MoveProxy(moving, bounds);

                var order = new List<int>();
                tree.Query(proxy =>
                {
                    order.Add(tree.GetUserData(proxy));
                    return true;
                }, left.Union(right));
                Assert.That(order, Is.EqualTo(preferLeft ? new[] { 1, 2, 0 } : new[] { 2, 1, 0 }));
            }
        }

        [Test]
        public void MoveProxyPreservesBoundsAndCategoryMasks()
        {
            var tree = new B2DynamicTree<int>();
            var proxies = new DynamicTree.Proxy[64];
            for (var i = 0; i < proxies.Length; i++)
            {
                var bounds = Box2.UnitCentered.Translated(new Vector2(i * 2, 0));
                proxies[i] = tree.CreateProxy(bounds, 1u << (i % 2), i);
            }

            var movedBounds = Box2.UnitCentered.Translated(new Vector2(9, 0));
            var enlargedBounds = Box2.UnitCentered.Translated(new Vector2(-4, 0));
            var originalBounds = Box2.UnitCentered.Translated(new Vector2(80, 0));

            List<int> Query(Box2 bounds, uint mask)
            {
                var found = new List<int>();
                tree.Query(bounds, mask, (_, id) =>
                {
                    found.Add(id);
                    return true;
                });
                return found;
            }

            tree.MoveProxy(proxies[40], movedBounds);
            Assert.That(Query(originalBounds, 1), Is.Empty);
            Assert.That(Query(movedBounds.Enlarged(0.25f), 1), Is.EquivalentTo(new[] { 4, 40 }));
            Assert.That(Query(movedBounds.Enlarged(0.25f), 2), Is.EqualTo(new[] { 5 }));

            tree.EnlargeProxy(proxies[1], enlargedBounds);
            tree.MoveProxy(proxies[40], originalBounds);
            tree.Rebuild(false);
            Assert.That(Query(movedBounds.Enlarged(-0.25f), 1), Is.Empty);
            Assert.That(Query(originalBounds, 1), Is.EqualTo(new[] { 40 }));
            Assert.That(Query(enlargedBounds, 2), Is.EqualTo(new[] { 1 }));
        }

        [Test]
        public void ClearReleasesOnlyAllocatedLeaves()
        {
            var tree = new B2DynamicTree<string>(capacity: 4);
            var expected = new HashSet<string>();

            // Do some bullshit to spam the tree.
            for (var i = 0; i < 100; i++)
            {
                var value = i.ToString();
                var id = tree.CreateProxy(Box2.UnitCentered.Translated(new Vector2(i, 0)), uint.MaxValue, value);
                if (i % 3 == 0)
                    tree.DestroyProxy(id);
                else
                    expected.Add(value);
            }

            tree.Rebuild(true);
            var capacity = tree.Capacity;
            var removed = new HashSet<string>();
            tree.Clear(ref removed, static (ref HashSet<string> values, in string value) =>
                Assert.That(values.Add(value), Is.True, "Each live leaf must be released exactly once"));
            Assert.That(removed, Is.EquivalentTo(expected));
            Assert.That(tree.NodeCount, Is.Zero);
            Assert.That(tree.ProxyCount, Is.Zero);
            Assert.That(tree.Capacity, Is.EqualTo(capacity));
            tree.Clear(ref removed, static (ref HashSet<string> values, in string value) => Assert.Fail("Already empty"));
            tree.Query(_ => { Assert.Fail("Cleared tree must not return leaves"); return false; }, Box2.UnitCentered.Enlarged(6767));

            var proxy = tree.CreateProxy(Box2.UnitCentered, uint.MaxValue, "new");
            tree.MoveProxy(proxy, Box2.UnitCentered.Enlarged(1));
            Assert.That(tree.GetUserData(proxy), Is.EqualTo("new"));
            tree.Rebuild(true);
            tree.DestroyProxy(proxy);
            Assert.That(tree.NodeCount, Is.Zero);
        }

        [Test]
        public void InvalidIndicesThrow()
        {
            var tree = new B2DynamicTree<int>();
            Assert.Throws<IndexOutOfRangeException>(() =>
                tree.PartitionMid(new DynamicTree.Proxy[64], new Vector2[4], 64));
        }

        [Test]
        public void AddAndQuery()
        {
            var dt = new B2DynamicTree<int>();

            for (var i = 0; i < aabbs1.Length; ++i)
            {
                dt.CreateProxy(aabbs1[i], uint.MaxValue, i);
            }

            var point = new Vector2(0, 0);
            var box2 = Box2.CenteredAround(point, new Vector2(0.1f, 0.1f));

            var results = new HashSet<int>();

            dt.Query(proxy =>
            {
                results.Add(dt.GetUserData(proxy));
                return true;
            }, box2);

            Assert.Multiple(() =>
            {
                for (var i = 0; i < aabbs1.Length; i++)
                {
                    var aabb = aabbs1[i];

                    if (aabb.Intersects(box2))
                    {
                        Assert.That(results, Does.Contain(i));
                    }
                }
            });
        }

        [Test]
        public void RebuildFullPreservesQueries()
        {
            var dt = new B2DynamicTree<int>();

            for (var i = 0; i < aabbs1.Length; ++i)
            {
                dt.CreateProxy(aabbs1[i], uint.MaxValue, i);
            }

            dt.Rebuild(true);

            var point = new Vector2(0, 0);
            var box = Box2.CenteredAround(point, new Vector2(0.1f, 0.1f));
            var results = new HashSet<int>();

            dt.Query(proxy =>
            {
                results.Add(dt.GetUserData(proxy));
                return true;
            }, box);

            Assert.Multiple(() =>
            {
                for (var i = 0; i < aabbs1.Length; i++)
                {
                    if (aabbs1[i].Intersects(box))
                    {
                        Assert.That(results, Does.Contain(i));
                    }
                }
            });
        }
    }
}
