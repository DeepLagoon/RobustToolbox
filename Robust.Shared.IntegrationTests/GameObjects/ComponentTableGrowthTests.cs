using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameObjects;

[TestFixture, TestOf(typeof(EntityManager))]
internal sealed class ComponentTableGrowthTests
{
    [Test]
    public void FullTableGrowsOnlyForNewKeysAndReusesFreedSlots()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var manager = (EntityManager) sim.Resolve<IEntityManager>();
        var component = new MetaDataComponent();
        var table = new Dictionary<EntityUid, IComponent>(65536);
        var capacity = table.Capacity;
        for (var i = 1; i <= capacity; i++)
            table.Add(new EntityUid(i), component);

        var first = new EntityUid(1);
        manager.PrepareComponentInsert(table, first);
        Assert.That(table.Capacity, Is.EqualTo(capacity));

        table.Remove(first);
        var next = new EntityUid(capacity + 1);
        manager.PrepareComponentInsert(table, next);
        table.Add(next, component);
        Assert.That(table.Capacity, Is.EqualTo(capacity));

        manager.PrepareComponentInsert(table, first);
        Assert.That(table.Capacity, Is.InRange(capacity + capacity / 4, capacity * 2 - 1));
        table.Add(first, component);
        Assert.That(table.Count, Is.EqualTo(capacity + 1));
        Assert.That(table[next], Is.SameAs(component));
        Assert.That(table[first], Is.SameAs(component));
    }

    [Test]
    public void SpawnCapacityHintPreservesOrderAndIgnoresOverrides()
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterComponents(f => f.RegisterClass<AppearanceComponent>())
            .RegisterPrototypes(pm => pm.LoadString("""
                - type: entity
                  id: NetworkedProbe
                  components:
                  - type: Eye
                  - type: Occluder
                  - type: JointRelayTarget
                  - type: ContainerContainer
                  - type: MapLight
                  - type: ChunkContainer
                  - type: CollisionWake
                  - type: Appearance
                """))
            .InitializeInstance();
        var manager = sim.Resolve<IEntityManager>();
        var prototype = sim.Resolve<IPrototypeManager>().Index<EntityPrototype>("NetworkedProbe");
        var first = manager.Spawn(prototype.ID);
        var order = manager.GetComponent<MetaDataComponent>(first).NetComponents.Keys.ToArray();
        var hint = prototype.SpawnNetCapacity;
        Assert.That(hint, Is.GreaterThanOrEqualTo(8));

        var overrides = new ComponentRegistry
        {
            { "Physics", new EntityPrototype.ComponentRegistryEntry(new PhysicsComponent()) },
            { "Joint", new EntityPrototype.ComponentRegistryEntry(new JointComponent()) }
        };
        var changed = manager.Spawn(prototype.ID, overrides);
        Assert.That(manager.HasComponent<JointComponent>(changed));
        Assert.That(prototype.SpawnNetCapacity, Is.EqualTo(hint));

        var next = manager.Spawn(prototype.ID);
        Assert.That(manager.GetComponent<MetaDataComponent>(next).NetComponents.Keys, Is.EqualTo(order));
        Assert.That(manager.HasComponent<JointComponent>(next), Is.False);
    }

    [Test]
    public void MapReservationPreservesExistingQueriesAndDeletion()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var manager = (EntityManager) sim.Resolve<IEntityManager>();
        var meta = manager.GetEntityQuery<MetaDataComponent>();
        var transform = manager.GetEntityQuery<TransformComponent>();
        var existing = manager.Spawn();
        var before = meta.GetComponent(existing);
        var oldTransform = transform.GetComponent(existing);

        manager.ReserveMapComponentTables(4096);
        manager.ReserveMapComponentTables(4096);
        manager.ReserveMapComponentTables(int.MaxValue);
        var added = manager.Spawn();

        Assert.That(meta.GetComponent(existing), Is.SameAs(before));
        Assert.That(transform.GetComponent(existing), Is.SameAs(oldTransform));
        Assert.That(meta.HasComponent(added));
        Assert.That(transform.HasComponent(added));

        manager.DeleteEntity(existing);
        Assert.That(meta.HasComponent(existing), Is.False);
        Assert.That(transform.HasComponent(existing), Is.False);
        Assert.That(meta.HasComponent(added));
    }
}
