using System.Collections.Generic;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Reflection;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.GameObjects;

internal sealed partial class EntityEventBusTests
{
    [Test]
    public void MoveListenerChangesAreVisibleToNestedAndSubsequentMoves()
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterComponents(f => f.RegisterClass<DummyComponent>())
            .RegisterEntitySystems(f => f.LoadExtraSystemType<MoveListeners>())
            .InitializeInstance();
        var em = sim.Resolve<EntityManager>();
        var moves = em.System<MoveListeners>();
        var transforms = em.System<SharedTransformSystem>();
        var uid = em.Spawn(null, new MapCoordinates(0, 0, sim.CreateMap().MapId));
        moves.Target = uid;
        Assert.That(MoveListenerCount(), Is.EqualTo(1));
        var transformFirst = CompIdx.Index<TransformComponent>().Value < CompIdx.Index<DummyComponent>().Value;

        transforms.OnGlobalMoveEvent += (ref MoveEvent ev) =>
        {
            if (ev.Sender == uid)
                moves.Calls.Add($"global {ev.NewPosition.Position.X}");
        };

        // The first handler adds a second subscriber and immediately moves the entity again.
        transforms.SetLocalPosition(uid, Vector2.UnitX);
        Assert.That(moves.Calls, Is.EqualTo(new[]
        {
            "transform 1", transformFirst ? "transform 2" : "extra 2",
            transformFirst ? "extra 2" : "transform 2", "global 2", "global 1",
        }));
        Assert.That(MoveListenerCount(), Is.EqualTo(2));

        // A pre-move observer can change the listener set before directed dispatch.
        transforms.OnBeforeMoveEvent += (ref MoveEvent ev) =>
        {
            if (ev.Sender != uid)
                return;
            if (ev.NewPosition.Position.X == 3)
                em.RemoveComponent<DummyComponent>(uid);
            else if (ev.NewPosition.Position.X == 4)
                em.AddComponent<DummyComponent>(uid);
        };

        moves.Calls.Clear();
        transforms.SetLocalPosition(uid, new Vector2(3, 0));
        Assert.That(MoveListenerCount(), Is.EqualTo(1));
        transforms.SetLocalPosition(uid, new Vector2(4, 0));
        Assert.That(moves.Calls, Is.EqualTo(new[]
        {
            "transform 3", "global 3", transformFirst ? "transform 4" : "extra 4",
            transformFirst ? "extra 4" : "transform 4", "global 4",
        }));
        em.DeleteEntity(uid);
        Assert.That(em.GetArchetypeIndex(uid), Is.EqualTo(EntityManager.NoArchetype));

        int MoveListenerCount() => em.EventBusInternal.GetEventTable(em.GetArchetypeIndex(uid))[typeof(MoveEvent)].Length;
    }

    [Test]
    public void OrderedMovesUseNormalDispatchEvenWithOneListener()
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterComponents(f => f.RegisterClass<DummyComponent>())
            .RegisterEntitySystems(f =>
            {
                f.LoadExtraSystemType<OrderedMoveListener>();
                f.LoadExtraSystemType<SecondMoveListener>();
            })
            .InitializeInstance();
        var em = sim.Resolve<EntityManager>();
        var transforms = em.System<SharedTransformSystem>();
        var uid = em.Spawn(null, new MapCoordinates(0, 0, sim.CreateMap().MapId));
        var calls = em.System<OrderedMoveListener>().Calls;
        calls.Clear();
        Assert.That(em.EventBusInternal.GetEventTable(em.GetArchetypeIndex(uid))[typeof(MoveEvent)], Has.Length.EqualTo(1));
        transforms.SetLocalPosition(uid, Vector2.UnitX);
        em.AddComponent<DummyComponent>(uid);
        transforms.SetLocalPosition(uid, Vector2.UnitY);
        Assert.That(calls, Is.EqualTo(new[] { "first", "first", "second" }));
    }

    [Reflect(false)]
    private sealed class MoveListeners : EntitySystem
    {
        public EntityUid Target;
        public readonly List<string> Calls = new();

        public override void Initialize()
        {
            SubscribeLocalEvent<TransformComponent, MoveEvent>(OnTransformMove);
            SubscribeLocalEvent<DummyComponent, MoveEvent>((Entity<DummyComponent> _, ref MoveEvent ev) =>
                Calls.Add($"extra {ev.NewPosition.Position.X}"));
        }

        private void OnTransformMove(EntityUid uid, TransformComponent component, ref MoveEvent ev)
        {
            if (uid != Target)
                return;

            Calls.Add($"transform {ev.NewPosition.Position.X}");
            if (ev.NewPosition.Position.X != 1)
                return;

            EntityManager.AddComponent<DummyComponent>(uid);
            EntityManager.System<SharedTransformSystem>().SetLocalPosition(uid, new Vector2(2, 0));
        }
    }

    [Reflect(false)]
    private sealed class OrderedMoveListener : EntitySystem
    {
        public readonly List<string> Calls = new();

        public override void Initialize()
        {
            SubscribeLocalEvent<TransformComponent, MoveEvent>(
                (Entity<TransformComponent> _, ref MoveEvent ev) => Calls.Add("first"),
                before: new[] { typeof(SecondMoveListener) });
        }
    }

    [Reflect(false)]
    private sealed class SecondMoveListener : EntitySystem
    {
        public override void Initialize()
        {
            SubscribeLocalEvent<DummyComponent, MoveEvent>((Entity<DummyComponent> _, ref MoveEvent ev) =>
                EntityManager.System<OrderedMoveListener>().Calls.Add("second"));
        }
    }
}
