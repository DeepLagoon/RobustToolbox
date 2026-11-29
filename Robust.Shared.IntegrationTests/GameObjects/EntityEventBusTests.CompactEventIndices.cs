using System.Reflection;
using System.Runtime.CompilerServices;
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
    public void PerEntityEventIndexStorageDoesNotContainGcReferences()
    {
        var (bus, sim, uid, component) = EntFactory();
        bus.SubscribeLocalEvent<MetaDataComponent, TestEvent>((_, _, _) => { });
        bus.LockSubscriptions();
        bus.OnEntityAdded(uid);
        var registration = sim.Resolve<IComponentFactory>().GetRegistration(CompIdx.Index<MetaDataComponent>());
        bus.OnComponentAdded(new AddedComponentEventArgs(new ComponentEventArgs(component, uid), registration));

        var table = bus._entEventTables[uid].EventIndices;
        var entries = (Array) table.GetType().GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(table)!;
        Assert.That(entries.Length, Is.GreaterThan(0));
        var hasReferences = (bool) typeof(RuntimeHelpers)
            .GetMethod(nameof(RuntimeHelpers.IsReferenceOrContainsReferences))!
            .MakeGenericMethod(entries.GetType().GetElementType()!)
            .Invoke(null, null)!;
        Assert.That(hasReferences, Is.False,
            "GC must not have to scan Type references in every entity's event index backing array.");
        var size = (int) typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!
            .MakeGenericMethod(entries.GetType().GetElementType()!).Invoke(null, null)!;
        Assert.That(size, Is.EqualTo(20),
            "A ValueTuple value can silently restore 24-byte entries through runtime alignment.");
    }

    private sealed class CompactIndexEvent;
}
