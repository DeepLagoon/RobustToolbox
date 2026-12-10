using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsOverrideParentCacheTests : RobustIntegrationTest
{
    [Test]
    public async Task CachedGlobalParentsRemainOrderedAndRefreshAfterReparenting()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var transforms = server.System<SharedTransformSystem>();
            var map = server.System<SharedMapSystem>().CreateMap();
            var a = em.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var b = em.SpawnEntity(null, new EntityCoordinates(map, Vector2.One));
            var child = em.SpawnEntity(null, new EntityCoordinates(a, Vector2.One));
            var sibling = em.SpawnEntity(null, new EntityCoordinates(a, Vector2.Zero));
            var pvs = server.System<PvsSystem>();
            var method = typeof(PvsSystem).GetMethod("CacheOverrideParents", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var entries = new List<PvsChunk.ChunkEntity>();
            var seen = new HashSet<EntityUid>();
            void Add(EntityUid uid)
            {
                object?[] arguments = [uid, entries, seen, null];
                Assert.That(method.Invoke(pvs, arguments), Is.True);
                Assert.That(arguments[3], Is.SameAs(em.GetComponent<TransformComponent>(uid)));
            }
            Add(child);
            Add(sibling);
            Add(a);
            Add(child);
            Assert.That(entries.Select(entry => entry.Uid), Is.EqualTo(new[] { map, a, child, sibling }));
            transforms.SetCoordinates(child, new EntityCoordinates(b, Vector2.One));
            entries.Clear();
            seen.Clear();
            Add(child);
            Assert.That(entries.Select(entry => entry.Uid), Is.EqualTo(new[] { map, b, child }),
                "Only a single cache preparation may reuse a parent chain.");
        });
    }
}
