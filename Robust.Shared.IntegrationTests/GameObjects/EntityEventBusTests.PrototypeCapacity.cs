using System;
using System.Reflection;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Reflection;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameObjects;

internal sealed partial class EntityEventBusTests
{
    [Test]
    public void NormalPrototypeSpawnsPopulateTheCapacityCache()
    {
        var simulation = RobustServerSimulation.NewSimulation()
            .RegisterPrototypes(prototypes => prototypes.LoadString("- type: entity\n  id: EventCapacityEntity\n"))
            .RegisterEntitySystems(systems => systems.LoadExtraSystemType<CapacitySpawnSystem>())
            .InitializeInstance();
        var manager = simulation.Resolve<EntityManager>();
        var prototype = simulation.Resolve<IPrototypeManager>().Index<EntityPrototype>("EventCapacityEntity");
        var map = simulation.CreateMap().Uid;
        var uid = manager.SpawnEntity(prototype.ID, new Robust.Shared.Map.EntityCoordinates(map, default));
        var field = typeof(EntityEventBus).GetField("_prototypeEventCapacities", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cache = field.GetValue(manager.EventBusInternal)!;
        object?[] parameters = [prototype, null];
        Assert.That(cache.GetType().GetMethod("TryGetValue")!.Invoke(cache, parameters), Is.EqualTo(true));
        var probe = new CapacitySpawnProbe();
        manager.EventBus.RaiseLocalEvent(uid, ref probe);
        Assert.That(probe.Calls, Is.EqualTo(2), "Both core components must keep their directed subscriptions.");
        manager.DeleteEntity(uid);
    }

    [Test]
    public void PrototypePresizingPreservesFreeListDispatchAndSubscriptionReset()
    {
        var (bus, sim, uid, metadata) = EntFactory();
        var components = sim.Resolve<IComponentFactory>();
        var manager = sim.Resolve<EntityManager>();
        var transform = manager.TransformQuery.Comp(uid);
        var calls = new List<string>();
        var probes = 0;
        bus.SubscribeLocalEvent<MetaDataComponent, TestEvent>((_, _, _) => calls.Add("metadata"));
        bus.SubscribeLocalEvent<TransformComponent, TestEvent>((_, _, _) => calls.Add("transform"));
        Register<int>(); Register<string>(); Register<long>(); Register<double>(); Register<byte>();
        Register<short>(); Register<float>(); Register<decimal>(); Register<DateTime>(); Register<Guid>();
        bus.LockSubscriptions();
        bus.OnEntityAdded(uid);
        Add(metadata, components.GetRegistration(CompIdx.Index<MetaDataComponent>()));
        var table = bus._entEventTables[uid];
        Assert.That(table.Free, Is.GreaterThanOrEqualTo(0), "The old free tail must survive pre-sizing.");
        var prototype = new EntityPrototype();
        bus.PrepareEntityPrototypeTable(uid, prototype);
        var storage = table.ComponentLists;
        Assert.That(storage.Length, Is.GreaterThanOrEqualTo(12));
        Add(transform, components.GetRegistration(CompIdx.Index<TransformComponent>()));
        Assert.That(table.ComponentLists, Is.SameAs(storage), "The advertised prototype must fit without another growth.");
        bus.RaiseLocalEvent(uid, new TestEvent(0));
        Assert.That(calls, Is.EqualTo(new[] { "transform", "metadata" }));
        ProbeAll();
        Assert.That(probes, Is.EqualTo(10));
        bus.OnComponentRemoved(new RemovedComponentEventArgs(new ComponentEventArgs(transform, uid),
            false, default!, CompIdx.Index<TransformComponent>()));
        ProbeAll();
        Assert.That(probes, Is.EqualTo(10));
        Add(transform, components.GetRegistration(CompIdx.Index<TransformComponent>()));
        ProbeAll();
        Assert.That(probes, Is.EqualTo(20));
        Assert.That(table.ComponentLists, Is.SameAs(storage));
        // A re-frozen bus can have a different subscription shape for the same
        // prototype object. Cached capacities must not survive the reset.
        bus.ClearSubscriptions();
        bus.SubscribeLocalEvent<MetaDataComponent, TestEvent>((_, _, _) => calls.Add("reset"));
        bus.LockSubscriptions();
        bus.OnEntityAdded(uid);
        bus.PrepareEntityPrototypeTable(uid, prototype);
        Assert.That(bus._entEventTables[uid].ComponentLists.Length, Is.EqualTo(8));
        Add(metadata, components.GetRegistration(CompIdx.Index<MetaDataComponent>()));
        bus.RaiseLocalEvent(uid, new TestEvent(0));
        Assert.That(calls[^1], Is.EqualTo("reset"));

        void Register<T>() => bus.SubscribeLocalEvent<TransformComponent, CapacityProbe<T>>((_, _, _) => probes++);
        void Probe<T>() => bus.RaiseLocalEvent(uid, new CapacityProbe<T>());
        void ProbeAll()
        {
            Probe<int>(); Probe<string>(); Probe<long>(); Probe<double>(); Probe<byte>();
            Probe<short>(); Probe<float>(); Probe<decimal>(); Probe<DateTime>(); Probe<Guid>();
        }
        void Add(IComponent component, ComponentRegistration registration) => bus.OnComponentAdded(
            new AddedComponentEventArgs(new ComponentEventArgs(component, uid), registration));
    }

    [Test]
    public void PrototypePresizingReducesRepeatedTableConstructionAllocations()
    {
        var (bus, sim, _, _) = EntFactory();
        var components = sim.Resolve<IComponentFactory>();
        Register<int>(); Register<string>(); Register<long>(); Register<double>(); Register<byte>();
        Register<short>(); Register<float>(); Register<decimal>(); Register<DateTime>(); Register<Guid>();
        bus.LockSubscriptions();
        var prototype = new EntityPrototype();
        var registration = components.GetRegistration(CompIdx.Index<MetaDataComponent>());
        // The prototype estimate includes both core types; only metadata has
        // subscriptions in this isolated allocation fixture.
        Measure(true, 64);
        Measure(false, 64);
        var ordinary = Measure(false, 4000);
        var presized = Measure(true, 4000);
        TestContext.WriteLine($"Event table bytes: ordinary={ordinary}; presized={presized}");
        Assert.That(presized, Is.LessThan(ordinary * .8), "Avoid the repeated 8 -> 16 list and 3 -> 7 -> 17 index growth.");

        long Measure(bool prepare, int count)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++)
            {
                var uid = new EntityUid(100000 + i);
#pragma warning disable CS0618
                var component = new MetaDataComponent { Owner = uid };
#pragma warning restore CS0618
                bus.OnEntityAdded(uid);
                if (prepare) bus.PrepareEntityPrototypeTable(uid, prototype);
                bus.OnComponentAdded(new AddedComponentEventArgs(new ComponentEventArgs(component, uid), registration));
                bus.OnEntityDeleted(uid);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        void Register<T>() => bus.SubscribeLocalEvent<MetaDataComponent, CapacityProbe<T>>((_, _, _) => { });
    }

    private sealed class CapacityProbe<T>;

    [ByRefEvent]
    private struct CapacitySpawnProbe { public int Calls; }

    [Reflect(false)]
    private sealed class CapacitySpawnSystem : EntitySystem
    {
        public override void Initialize()
        {
            SubscribeLocalEvent<MetaDataComponent, CapacitySpawnProbe>((EntityUid _, MetaDataComponent _, ref CapacitySpawnProbe probe) => probe.Calls++);
            SubscribeLocalEvent<TransformComponent, CapacitySpawnProbe>((EntityUid _, TransformComponent _, ref CapacitySpawnProbe probe) => probe.Calls++);
        }
    }
}
