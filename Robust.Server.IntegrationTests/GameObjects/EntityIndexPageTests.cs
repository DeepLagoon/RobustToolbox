using System.Numerics;
using System.Reflection;
using NUnit.Framework;
using Robust.Shared.Containers;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameObjects;

[TestFixture]
public sealed class EntityIndexPageTests : RobustIntegrationTest
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Prototype = "EntityIndexPageProbe";
    private const string SavedPrototype = "EntityIndexPageContainer";

    private static ServerIntegrationOptions Options() => new()
    {
        Pool = false,
        ExtraPrototypes = $"""
            - type: entity
              id: {Prototype}
              components:
              - type: Eye
            - type: entity
              id: {SavedPrototype}
              components:
              - type: ContainerContainer
            """,
    };

    [Test]
    public async Task OnlyCompletelyEmptyPagesAreReleased()
    {
        using var server = StartServer(Options());
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var em = (EntityManager) server.EntMan;
            em.FlushEntities();
            var ids = Enumerable.Range(0, 1024).Select(_ => em.Spawn(Prototype)).ToArray();
            AssertPages(em, ids);

            var retained = ids.Where(uid => uid.Id is 255 or 256 or 511 or 768).ToArray();
            Assert.That(retained.Length, Is.EqualTo(4));
            foreach (var uid in ids.Except(retained))
                em.DeleteEntity(uid);

            AssertPages(em, retained);
            foreach (var uid in retained)
            {
                var before = em.GetArchetypeIndex(uid);
                Assert.That(em.GetArchetype(before).Has(CompIdx.Index<EyeComponent>()), Is.True);
                em.RemoveComponent<EyeComponent>(uid);
                Assert.That(em.GetArchetypeIndex(uid), Is.Not.EqualTo(before));
                em.AddComponent<EyeComponent>(uid);
                Assert.That(em.GetArchetypeIndex(uid), Is.EqualTo(before));
            }

            // Removing one of two occupants must leave the other visible.
            em.DeleteEntity(retained[1]);
            em.ArchetypeRemoveEntity(retained[1]);
            AssertPages(em, retained.Except([retained[1]]).ToArray());
            em.FlushEntities();
            AssertPages(em, []);
            var next = em.Spawn(Prototype);
            Assert.That(next.Id, Is.GreaterThan(ids[^1].Id));
            AssertPages(em, [next]);
            foreach (var uid in ids)
                Assert.That(em.GetArchetypeIndex(uid), Is.EqualTo(EntityManager.NoArchetype));
        });
    }

    [Test]
    public async Task DenseLookupAtPageBoundariesAndAfterLargeUidGaps()
    {
        using var server = StartServer(Options());
        await server.WaitIdleAsync();
        await server.WaitAssertion(() =>
        {
            var em = (EntityManager) server.EntMan;
            em.FlushEntities();
            var columns = (Array) typeof(EntityManager)
                .GetField("_entTraitJaggedArray", Instance)!.GetValue(em)!;
            var metadata = columns.GetValue(em.GetDenseIndex(CompIdx.Index<MetaDataComponent>()))!;
            var transforms = columns.GetValue(em.GetDenseIndex(CompIdx.Index<TransformComponent>()))!;
            var alive = new Dictionary<EntityUid, (MetaDataComponent Meta, TransformComponent Xform)>();
            var last = em.GenerateEntityUid().Id;

            foreach (var target in new[] { 255, 256, 257, 511, 512, 513, 1023, 1024, 1025,
                         262143, 262144, 262145, 524287, 524288, 524289, 900000 })
            {
                // Leave gaps without assigning a previously issued UID.
                while (last + 1 < target)
                    last = em.GenerateEntityUid().Id;

                var uid = em.Spawn(Prototype);
                last = uid.Id;
                Assert.That(last, Is.EqualTo(target));
                alive.Add(uid, (em.GetComponent<MetaDataComponent>(uid), em.GetComponent<TransformComponent>(uid)));

                foreach (var column in new[] { metadata, transforms })
                {
                    var capacity = (int) column.GetType().GetProperty("Capacity")!.GetValue(column)!;
                    Assert.That(capacity, Is.GreaterThan(last));
                    Assert.That(capacity - last, Is.LessThanOrEqualTo(256 * 1024));
                    if (target == 512)
                        Assert.That(capacity, Is.EqualTo(1024));
                    if (target == 524288)
                        Assert.That(capacity, Is.EqualTo(786432));
                }

                Assert.That(em.HasComponent<MetaDataComponent>(new EntityUid(last + 1)), Is.False);
                Assert.That(em.HasComponent<TransformComponent>(new EntityUid(last + 1)), Is.False);
                foreach (var (previous, components) in alive)
                {
                    Assert.That(em.GetComponent<MetaDataComponent>(previous), Is.SameAs(components.Meta));
                    Assert.That(em.GetComponent<TransformComponent>(previous), Is.SameAs(components.Xform));
                }
            }

            AssertPages(em, alive.Keys);
            em.FlushEntities();
            AssertPages(em, []);
            foreach (var uid in alive.Keys)
            {
                Assert.That(em.HasComponent<MetaDataComponent>(uid), Is.False);
                Assert.That(em.HasComponent<TransformComponent>(uid), Is.False);
            }
        });
    }

    [Test]
    public async Task SavedEntitiesRestoreAcrossPagesAfterMapDeletion()
    {
        using var server = StartServer(Options());
        await server.WaitIdleAsync();
        var path = new ResPath("entity-index-pages.yml");
        var em = (EntityManager) server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var loader = server.System<MapLoaderSystem>();
        var removed = new HashSet<EntityUid>();
        await server.WaitAssertion(() =>
        {
            em.FlushEntities();
            var map = maps.CreateMap(out var id);
            removed.Add(map);
            for (var i = 0; i < 257; i++)
                removed.Add(em.SpawnAttachedTo(SavedPrototype, new EntityCoordinates(map, new Vector2(i, 0))));

            Assert.That(loader.TrySaveMap(id, path), Is.True);
            maps.DeleteMap(id);
            AssertPages(em, []);
        });

        for (var cycle = 0; cycle < 2; cycle++)
        {
            await server.WaitRunTicks(1);
            await server.WaitAssertion(() =>
            {
                Assert.That(loader.TryLoadMap(path, out var loaded, out _), Is.True);
                var map = loaded!.Value;
                var restored = new List<EntityUid> { map.Owner };
                var children = em.GetComponent<TransformComponent>(map.Owner).ChildEnumerator;
                while (children.MoveNext(out var uid))
                {
                    Assert.That(em.HasComponent<ContainerManagerComponent>(uid), Is.True);
                    Assert.That(em.GetComponent<TransformComponent>(uid).MapUid, Is.EqualTo(map.Owner));
                    var index = em.GetArchetypeIndex(uid);
                    Assert.That(em.GetArchetype(index).Has(CompIdx.Index<ContainerManagerComponent>()), Is.True);
                    restored.Add(uid);
                }

                Assert.That(restored.Count, Is.EqualTo(258));
                Assert.That(removed.Overlaps(restored), Is.False);
                AssertPages(em, restored);
                foreach (var old in removed)
                {
                    Assert.That(em.GetArchetypeIndex(old), Is.EqualTo(EntityManager.NoArchetype));
                    Assert.That(em.HasComponent<MetaDataComponent>(old), Is.False);
                    Assert.That(em.HasComponent<TransformComponent>(old), Is.False);
                }

                removed.UnionWith(restored);
                maps.DeleteMap(map.Comp.MapId);
                AssertPages(em, []);
            });
        }
    }

    // Inspect the private storage in tests, without adding any engine diagnostics
    // or exposing a mutable page through a public API.
    private static void AssertPages(EntityManager em, IReadOnlyCollection<EntityUid> live)
    {
        var index = typeof(EntityManager).GetField("_entArchetypes", Instance)!.GetValue(em)!;
        var type = index.GetType();
        var pages = (int[][]) type.GetField("_pages", Instance)!.GetValue(index)!;
        var counts = (ushort[]) type.GetField("_counts", Instance)!.GetValue(index)!;
        var empty = (int[]) type.GetField("EmptyPage", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var spare = (int[]?) type.GetField("_spare", Instance)!.GetValue(index);
        var occupied = new HashSet<int[]>();
        var total = 0;
        Assert.That(empty, Has.All.EqualTo(EntityManager.NoArchetype));
        for (var i = 0; i < pages.Length; i++)
        {
            if (counts[i] == 0)
            {
                Assert.That(pages[i], Is.SameAs(empty));
                continue;
            }

            Assert.That(occupied.Add(pages[i]), Is.True);
            Assert.That(pages[i].Count(a => a != EntityManager.NoArchetype), Is.EqualTo(counts[i]));
            total += counts[i];
        }

        Assert.That(total, Is.EqualTo(live.Count));
        foreach (var uid in live)
            Assert.That(em.GetArchetypeIndex(uid), Is.GreaterThanOrEqualTo(0));

        if (spare == null)
            return;

        Assert.That(spare, Is.Not.SameAs(empty));
        Assert.That(occupied.Contains(spare), Is.False);
        Assert.That(spare, Has.All.EqualTo(EntityManager.NoArchetype));
    }
}
