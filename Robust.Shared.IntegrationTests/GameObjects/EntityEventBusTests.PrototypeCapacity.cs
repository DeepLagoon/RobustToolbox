using System;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Reflection;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameObjects;

internal sealed partial class EntityEventBusTests
{
    [Test]
    public void NormalPrototypeSpawnsReuseArchetypeChainAndDispatch()
    {
        var simulation = RobustServerSimulation.NewSimulation()
            .RegisterPrototypes(prototypes => prototypes.LoadString("- type: entity\n  id: EventCapacityEntity\n"))
            .RegisterEntitySystems(systems => systems.LoadExtraSystemType<CapacitySpawnSystem>())
            .InitializeInstance();
        var manager = simulation.Resolve<EntityManager>();
        var prototype = simulation.Resolve<IPrototypeManager>().Index<EntityPrototype>("EventCapacityEntity");
        var map = simulation.CreateMap().Uid;
        var uid = manager.SpawnEntity(prototype.ID, new Robust.Shared.Map.EntityCoordinates(map, default));
        var factory = simulation.Resolve<IComponentFactory>();
        var chain = prototype.GetLoadPlan(factory).ArchetypeFrom;
        Assert.That(chain, Is.Not.Null);
        var second = manager.SpawnEntity(prototype.ID, new Robust.Shared.Map.EntityCoordinates(map, default));
        Assert.That(prototype.GetLoadPlan(factory).ArchetypeFrom, Is.SameAs(chain));
        Assert.That(manager.GetArchetypeIndex(second), Is.EqualTo(manager.GetArchetypeIndex(uid)));
        var probe = new CapacitySpawnProbe();
        manager.EventBus.RaiseLocalEvent(uid, ref probe);
        Assert.That(probe.Calls, Is.EqualTo(2), "Both core components must keep their directed subscriptions.");
        manager.EventBus.RaiseLocalEvent(second, ref probe);
        Assert.That(probe.Calls, Is.EqualTo(4));
        manager.DeleteEntity(uid);
        manager.DeleteEntity(second);
    }

    [Test]
    public void ArchetypeTransitionsPreserveDispatchAndSubscriptionReset()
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
        var metadataArchetype = manager.GetArchetypeIndex(uid);
        var metadataHandlers = bus.GetEventTable(metadataArchetype)[typeof(TestEvent)];
        Assert.That(metadataHandlers, Has.Length.EqualTo(1));
        Add(transform, components.GetRegistration(CompIdx.Index<TransformComponent>()));
        var both = manager.GetArchetypeIndex(uid);
        var bothHandlers = bus.GetEventTable(both)[typeof(TestEvent)];
        Assert.That(bothHandlers, Has.Length.EqualTo(2));
        bus.RaiseLocalEvent(uid, new TestEvent(0));
        Assert.That(calls, Is.EqualTo(CompIdx.Index<MetaDataComponent>().Value < CompIdx.Index<TransformComponent>().Value
            ? new[] { "metadata", "transform" } : new[] { "transform", "metadata" }));
        ProbeAll();
        Assert.That(probes, Is.EqualTo(10));
        bus.OnComponentRemoved(new RemovedComponentEventArgs(new ComponentEventArgs(transform, uid),
            false, default!, CompIdx.Index<TransformComponent>()));
        ProbeAll();
        Assert.That(probes, Is.EqualTo(10));
        Assert.That(manager.GetArchetypeIndex(uid), Is.EqualTo(metadataArchetype));
        Assert.That(bus.GetEventTable(metadataArchetype)[typeof(TestEvent)], Is.SameAs(metadataHandlers));
        Add(transform, components.GetRegistration(CompIdx.Index<TransformComponent>()));
        ProbeAll();
        Assert.That(probes, Is.EqualTo(20));
        Assert.That(manager.GetArchetypeIndex(uid), Is.EqualTo(both));
        Assert.That(bus.GetEventTable(both)[typeof(TestEvent)], Is.SameAs(bothHandlers));
        bus.ClearSubscriptions();
        bus.SubscribeLocalEvent<MetaDataComponent, TestEvent>((_, _, _) => calls.Add("reset"));
        bus.LockSubscriptions();
        bus.OnEntityAdded(uid);
        Assert.That(bus.GetEventTable(both).ContainsKey(typeof(CapacityProbe<int>)), Is.False);
        Assert.That(bus.GetEventTable(both)[typeof(TestEvent)], Has.Length.EqualTo(1));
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
    public void RepeatedArchetypeTransitionsAndDirectedDispatchAllocateNoEventTables()
    {
        var (bus, sim, uid, component) = EntFactory();
        var registration = sim.Resolve<IComponentFactory>().GetRegistration(CompIdx.Index<MetaDataComponent>());
        var added = new AddedComponentEventArgs(new ComponentEventArgs(component, uid), registration);
        var probe = new CapacityProbe<int>();
        var calls = 0;
        bus.SubscribeLocalEvent<MetaDataComponent, CapacityProbe<int>>((_, _, _) => calls++);
        bus.LockSubscriptions();
        Run(64);
        var before = GC.GetAllocatedBytesForCurrentThread();
        Run(4000);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
        Assert.That(calls, Is.EqualTo(4064));

        void Run(int count)
        {
            for (var i = 0; i < count; i++)
            {
                bus.OnEntityAdded(uid);
                bus.OnComponentAdded(added);
                bus.RaiseLocalEvent(uid, probe);
                bus.OnEntityDeleted(uid);
            }
        }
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
