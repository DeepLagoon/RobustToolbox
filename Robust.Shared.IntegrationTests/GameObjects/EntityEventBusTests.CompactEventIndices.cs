using NUnit.Framework;
using Robust.Shared.GameObjects;

namespace Robust.UnitTesting.Shared.GameObjects;

internal sealed partial class EntityEventBusTests
{
    [Test]
    public void EventIdsSurviveResubscriptionRefreezeAndClear()
    {
        var (bus, sim, uid, component) = EntFactory();
        var registration = sim.Resolve<IComponentFactory>().GetRegistration(CompIdx.Index<MetaDataComponent>());
        var calls = new List<string>();

        for (var cycle = 0; cycle < 2; cycle++)
        {
            // A broadcast subscription may create the common event metadata first.
            bus.SubscribeEvent<TestEvent>(EventSource.Local, new TestEventSubscriber(), _ => calls.Add("broadcast"));
            bus.SubscribeLocalEvent<MetaDataComponent, CompactIndexEvent>((_, _, _) => calls.Add("other"));
            bus.SubscribeLocalEvent<MetaDataComponent, TestEvent>((_, _, _) => calls.Add("removed"));
            bus.UnsubscribeLocalEvent<MetaDataComponent, TestEvent>();
            bus.SubscribeLocalEvent<MetaDataComponent, TestEvent>((_, _, _) => calls.Add("directed"));
            bus.LockSubscriptions();
            bus.LockSubscriptions();

            bus.OnEntityAdded(uid);
            AddComponent();
            bus.RaiseLocalEvent(uid, new TestEvent(0), true);
            bus.RaiseLocalEvent(uid, new CompactIndexEvent());
            Assert.That(calls, Is.EqualTo(new[] { "directed", "broadcast", "other" }));
            calls.Clear();

            bus.OnComponentRemoved(new RemovedComponentEventArgs(
                new ComponentEventArgs(component, uid), false, default!, registration.Idx));
            bus.RaiseLocalEvent(uid, new TestEvent(0), true);
            bus.RaiseLocalEvent(uid, new CompactIndexEvent());
            Assert.That(calls, Is.EqualTo(new[] { "broadcast" }));
            calls.Clear();

            AddComponent();
            bus.RaiseLocalEvent(uid, new CompactIndexEvent());
            bus.RaiseLocalEvent(uid, new TestEvent(0));
            Assert.That(calls, Is.EqualTo(new[] { "other", "directed" }));
            calls.Clear();

            bus.ClearSubscriptions();
            bus.RaiseLocalEvent(uid, new TestEvent(0), true);
            Assert.That(calls, Is.Empty);
        }

        void AddComponent() => bus.OnComponentAdded(
            new AddedComponentEventArgs(new ComponentEventArgs(component, uid), registration));
    }

    [Test]
    public void SameArchetypeSharesDispatchEntriesAcrossEntities()
    {
        var (bus, sim, first, _) = EntFactory();
        var manager = sim.Resolve<EntityManager>();
        var calls = new List<EntityUid>();
        bus.SubscribeLocalEvent<MetaDataComponent, TestEvent>((uid, component, _) =>
        {
            Assert.That(component, Is.SameAs(manager.MetaQuery.Comp(uid)));
            calls.Add(uid);
        });
        bus.LockSubscriptions();

        var second = manager.Spawn();
        var archetype = manager.GetArchetypeIndex(first);
        Assert.That(manager.GetArchetypeIndex(second), Is.EqualTo(archetype));
        var entries = bus.GetEventTable(archetype)[typeof(TestEvent)];
        Assert.That(entries, Has.Length.EqualTo(1));
        bus.RaiseLocalEvent(first, new TestEvent(0));
        bus.RaiseLocalEvent(second, new TestEvent(0));
        Assert.That(calls, Is.EqualTo(new[] { first, second }));
        Assert.That(bus.GetEventTable(manager.GetArchetypeIndex(second))[typeof(TestEvent)], Is.SameAs(entries));
    }

    private sealed class CompactIndexEvent;
}
