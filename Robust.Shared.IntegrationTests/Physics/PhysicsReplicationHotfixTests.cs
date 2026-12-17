using System.Numerics;
using Moq;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class PhysicsReplicationHotfixTests
{
    [Test]
    public void StationarySolverOutputStillAppliesAfterAnEarlierMoveChangesVelocity()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = sim.CreateMap();
        var config = sim.Resolve<IConfigurationManager>();
        config.SetCVar(CVars.NetTickrate, 30);
        config.SetCVar(CVars.TargetMinimumTickrate, 30);

        Entity<PhysicsComponent> Spawn(Vector2 position)
        {
            var uid = entities.SpawnEntity(null, new MapCoordinates(position, map.MapId));
            var body = entities.AddComponent<PhysicsComponent>(uid);
            entities.System<FixtureSystem>().CreateFixture(uid, "body",
                new Fixture(new PhysShapeCircle(.1f), 1, 1, true), body: body);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetSleepingAllowed(uid, body, false);
            physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
            return (uid, body);
        }

        var first = Spawn(Vector2.Zero);
        var second = Spawn(new Vector2(5, 0));
        EntityUid firstMove = default;
        void RecordFirst(ref MoveEvent ev)
        {
            if (!firstMove.IsValid() && (ev.Sender == first.Owner || ev.Sender == second.Owner))
                firstMove = ev.Sender;
        }

        transforms.OnGlobalMoveEvent += RecordFirst;
        try { physics.Update(1f / 30); }
        finally { transforms.OnGlobalMoveEvent -= RecordFirst; }
        Assert.That(firstMove.IsValid(), Is.True);
        var later = firstMove == first.Owner ? second : first;
        physics.SetLinearVelocity(later.Owner, Vector2.Zero, body: later.Comp);
        var position = entities.GetComponent<TransformComponent>(later.Owner).LocalPosition;
        var changed = false;
        void ChangeLaterBody(ref MoveEvent ev)
        {
            if (ev.Sender == firstMove)
                changed = physics.SetLinearVelocity(later.Owner, Vector2.UnitY, body: later.Comp);
        }

        transforms.OnGlobalMoveEvent += ChangeLaterBody;
        try { physics.Update(1f / 30); }
        finally { transforms.OnGlobalMoveEvent -= ChangeLaterBody; }
        Assert.That(changed, Is.True);
        Assert.That(later.Comp.LinearVelocity, Is.EqualTo(Vector2.Zero));
        Assert.That(entities.GetComponent<TransformComponent>(later.Owner).LocalPosition, Is.EqualTo(position));
        Assert.That(later.Comp.Awake, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ReenteringJointEndUsesTheExistingJointInstance(bool missingA)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var map = sim.CreateMap();
        var a = entities.SpawnEntity(null, new MapCoordinates(Vector2.Zero, map.MapId));
        var b = entities.SpawnEntity(null, new MapCoordinates(Vector2.One, map.MapId));
        entities.AddComponent<PhysicsComponent>(a);
        entities.AddComponent<PhysicsComponent>(b);
        var joints = entities.System<SharedJointSystem>();
        var original = joints.CreateWeldJoint(a, b, "reentry");
        var aJoints = entities.GetComponent<JointComponent>(a);
        var bJoints = entities.GetComponent<JointComponent>(b);
        (missingA ? aJoints : bJoints).Joints.Remove("reentry");

        joints.CreateWeldJoint(a, b, "reentry");
        Assert.That(aJoints.Joints["reentry"], Is.SameAs(original));
        Assert.That(bJoints.Joints["reentry"], Is.SameAs(original));
        joints.RemoveJoint(original);
        Assert.That(aJoints.Joints, Is.Empty);
        Assert.That(bJoints.Joints, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RestingBodyOnDistantRotatedGridDoesNotDriftOrDirty(bool offsetCenter)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        var timing = sim.Resolve<IGameTiming>();
        Mock.Get(timing).SetupProperty(t => t.CurTick, GameTick.First);
        var maps = entities.System<SharedMapSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var grid = maps.CreateGridEntity(sim.CreateMap().MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        transforms.SetLocalPositionRotation(grid, new Vector2(1994.3861f, -22616.959f), new Angle(2.413));
        var uid = entities.SpawnEntity(null, new EntityCoordinates(grid, new Vector2(44.48584f, 26.044922f)));
        transforms.SetLocalRotation(uid, new Angle(0.317));
        var body = entities.AddComponent<PhysicsComponent>(uid);
        var center = offsetCenter ? new Vector2(0.25f, -0.125f) : Vector2.Zero;
        entities.System<FixtureSystem>().CreateFixture(uid, "body",
            new Fixture(new PhysShapeCircle(0.1f, center), 1, 1, true), body: body);
        physics.SetBodyType(uid, BodyType.Dynamic, body: body);
        physics.SetSleepingAllowed(uid, body, false);
        physics.Update(1f / 30);
        var xform = entities.GetComponent<TransformComponent>(uid);
        var originalPosition = xform.LocalPosition;
        var originalRotation = xform.LocalRotation;
        var fromTick = timing.CurTick + 1;
        timing.CurTick = fromTick + 1;
        var moves = 0;
        void OnMove(ref MoveEvent ev) { if (ev.Sender == uid) moves++; }
        transforms.OnGlobalMoveEvent += OnMove;
        try
        {
            for (var i = 0; i < 30; i++)
            {
                physics.Update(1f / 30);
                timing.CurTick += 1;
            }
        }
        finally { transforms.OnGlobalMoveEvent -= OnMove; }
        Assert.Multiple(() =>
        {
            Assert.That(xform.LocalPosition, Is.EqualTo(originalPosition));
            Assert.That(xform.LocalRotation, Is.EqualTo(originalRotation));
            Assert.That(moves, Is.Zero);
            Assert.That(EntityManager.GetModifiedAspects(xform, fromTick), Is.Zero);
        });
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void TransformReplicatesOnlyChangedPoseFields(bool translate, bool rotate)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var timing = sim.Resolve<IGameTiming>();
        Mock.Get(timing).SetupProperty(t => t.CurTick, GameTick.First);
        var uid = entities.SpawnEntity(null, new MapCoordinates(Vector2.One, sim.CreateMap().MapId));
        var transforms = entities.System<SharedTransformSystem>();
        var xform = entities.GetComponent<TransformComponent>(uid);
        var position = translate ? 2 * Vector2.One : xform.LocalPosition;
        var rotation = rotate ? Angle.FromDegrees(90) : xform.LocalRotation;
        var fromTick = timing.CurTick + 1;
        timing.CurTick = fromTick + 1;
        var moves = 0;
        void OnMove(ref MoveEvent ev) { if (ev.Sender == uid) moves++; }
        transforms.OnGlobalMoveEvent += OnMove;
        try
        {
            transforms.SetLocalPositionRotation(uid, position, rotation, xform);
            transforms.SetLocalPositionRotation(uid, position, rotation, xform);
        }
        finally { transforms.OnGlobalMoveEvent -= OnMove; }

        var fields = entities.ComponentFactory.GetRegistration(CompIdx.Index<TransformComponent>()).NetworkedFieldLookup;
        var expected = (translate ? 1UL << fields[nameof(TransformComponent.LocalPosition)] : 0UL)
            | (rotate ? 1UL << fields[nameof(TransformComponent.LocalRotation)] : 0UL);
        Assert.Multiple(() =>
        {
            Assert.That(EntityManager.GetModifiedAspects(xform, fromTick), Is.EqualTo(expected));
            Assert.That(xform.LocalPosition, Is.EqualTo(position));
            Assert.That(xform.LocalRotation, Is.EqualTo(rotation));
            Assert.That(moves, Is.EqualTo(1), "Repeating the same pose must not raise another move event.");
        });
    }

    [Test]
    public void RotatingOffsetBodyKeepsItsCenterOfMass()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        var transforms = entities.System<SharedTransformSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var uid = entities.SpawnEntity(null, new MapCoordinates(new Vector2(3, 5), sim.CreateMap().MapId));
        var body = entities.AddComponent<PhysicsComponent>(uid);
        entities.System<FixtureSystem>().CreateFixture(uid, "body",
            new Fixture(new PhysShapeCircle(0.1f, new Vector2(0.25f, -0.125f)), 1, 1, true), body: body);
        physics.SetBodyType(uid, BodyType.Dynamic, body: body);
        physics.SetFixedRotation(uid, false, body: body);
        physics.SetLinearDamping(uid, body, 0);
        physics.SetAngularDamping(uid, body, 0);
        physics.SetSleepingAllowed(uid, body, false);
        physics.SetAngularVelocity(uid, 2, body: body);
        var xform = entities.GetComponent<TransformComponent>(uid);
        Vector2 Center()
        {
            var (worldPosition, worldRotation) = transforms.GetWorldPositionRotation(xform);
            return Transform.Mul(new Transform(worldPosition, worldRotation), body.LocalCenter);
        }
        var center = Center();
        var position = xform.LocalPosition;
        for (var i = 0; i < 60; i++) physics.Update(1f / 30);
        Assert.Multiple(() =>
        {
            Assert.That(body.LocalCenter, Is.Not.EqualTo(Vector2.Zero));
            Assert.That(xform.LocalPosition, Is.Not.EqualTo(position), "Rotation about an offset COM must move the origin.");
            Assert.That(Vector2.Distance(Center(), center), Is.LessThan(0.0002f));
            Assert.That(body.AngularVelocity, Is.EqualTo(2));
        });
    }

    [Test]
    public void RejectedAnchoredPoseDoesNotRaiseMoveOrDirtyState()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var timing = sim.Resolve<IGameTiming>();
        Mock.Get(timing).SetupProperty(t => t.CurTick, GameTick.First);
        var maps = entities.System<SharedMapSystem>();
        var grid = maps.CreateGridEntity(sim.CreateMap().MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        var uid = entities.SpawnEntity(null, new EntityCoordinates(grid, new Vector2(0.5f, 0.5f)));
        var transforms = entities.System<SharedTransformSystem>();
        transforms.AnchorEntity(uid);
        transforms.SetNoLocalRotation(uid, true);
        var xform = entities.GetComponent<TransformComponent>(uid);
        var original = xform.LocalPosition;
        var fromTick = timing.CurTick + 1;
        timing.CurTick = fromTick + 1;
        var moves = 0;
        void OnMove(ref MoveEvent ev) { if (ev.Sender == uid) moves++; }
        transforms.OnGlobalMoveEvent += OnMove;
        try { transforms.SetLocalPositionRotation(uid, new Vector2(5, 5), Angle.FromDegrees(90), xform); }
        finally { transforms.OnGlobalMoveEvent -= OnMove; }
        Assert.Multiple(() =>
        {
            Assert.That(xform.Anchored, Is.True);
            Assert.That(xform.LocalPosition, Is.EqualTo(original));
            Assert.That(xform.LocalRotation, Is.EqualTo(Angle.Zero));
            Assert.That(moves, Is.Zero);
            Assert.That(EntityManager.GetModifiedAspects(xform, fromTick), Is.Zero);
        });
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void SolverUsesDeltaAndPreservesReentrantFieldChanges(bool rotate, bool changeDuringMove)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var timing = sim.Resolve<IGameTiming>();
        Mock.Get(timing).SetupProperty(t => t.CurTick, GameTick.First);
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        var uid = entities.SpawnEntity(null, new MapCoordinates(Vector2.One, sim.CreateMap().MapId));
        var body = entities.AddComponent<PhysicsComponent>(uid);
        entities.System<FixtureSystem>().CreateFixture(uid, "body",
            new Fixture(new PhysShapeCircle(0.1f), 1, 1, true), body: body);
        var physics = entities.System<SharedPhysicsSystem>();
        physics.SetBodyType(uid, BodyType.Dynamic, body: body);
        physics.SetFixedRotation(uid, false, body: body);
        physics.SetLinearDamping(uid, body, 3);
        physics.SetAngularDamping(uid, body, 3);
        physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
        physics.SetAngularVelocity(uid, rotate ? 2 : 0, body: body);
        // Finish fixture/body initialization before measuring a steady-state tick.
        physics.Update(1f / 30);
        physics.SetLinearVelocity(uid, Vector2.UnitX, body: body);
        physics.SetAngularVelocity(uid, rotate ? 2 : 0, body: body);
        var fromTick = timing.CurTick + 1;
        timing.CurTick = fromTick + 1;
        var transforms = entities.System<SharedTransformSystem>();
        var changed = false;
        void OnMove(ref MoveEvent ev)
        {
            if (ev.Sender != uid || !changeDuringMove || changed) return;
            changed = true;
            physics.SetSleepingAllowed(uid, body, false);
        }
        transforms.OnGlobalMoveEvent += OnMove;
        try { physics.Update(1f / 30); }
        finally { transforms.OnGlobalMoveEvent -= OnMove; }
        var state = entities.GetComponentState(entities.EventBus, body, null, fromTick);
        Assert.That(state, Is.TypeOf<PhysicsComponentDeltaState>());
        var delta = (PhysicsComponentDeltaState) state!;
        var expected = (1UL << PhysicsComponentDeltaState.LinearVelocityIndex)
            | (rotate ? 1UL << PhysicsComponentDeltaState.AngularVelocityIndex : 0UL)
            | (changeDuringMove ? 1UL << PhysicsComponentDeltaState.SleepingAllowedIndex : 0UL);
        Assert.Multiple(() =>
        {
            Assert.That(delta.ChangedFields, Is.EqualTo(expected));
            Assert.That(delta.LinearVelocity, Is.EqualTo(body.LinearVelocity));
            Assert.That(body.LinearVelocity.X, Is.InRange(0.01f, 0.99f), "Damping must still be simulated.");
            Assert.That(changed, Is.EqualTo(changeDuringMove));
            if (rotate) Assert.That(delta.AngularVelocity, Is.EqualTo(body.AngularVelocity));
            if (changeDuringMove) Assert.That(delta.SleepingAllowed, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void StationarySolverBodiesFollowParentWithoutExtraLocalMovement(bool prepareMoves)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        cfg.SetCVar(CVars.PrepareFixtureMoves, prepareMoves);
        var maps = entities.System<SharedMapSystem>();
        var transform = entities.System<SharedTransformSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var map = sim.CreateMap();
        var grid = maps.CreateGridEntity(map.MapId);
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        // Keep the resting body's origin over a real tile. Otherwise the first
        // physics move may legitimately traverse it off this one-tile grid.
        maps.SetTile(grid, new Vector2i(44, 26), new Tile(1));
        transform.SetLocalPositionRotation(grid, new Vector2(2000, -22000), new Angle(2.413));
        (EntityUid Uid, PhysicsComponent Body, TransformComponent Transform) Spawn(EntityCoordinates coords, bool offset)
        {
            var uid = entities.SpawnEntity(null, coords);
            var body = entities.AddComponent<PhysicsComponent>(uid);
            entities.System<FixtureSystem>().CreateFixture(uid, "body",
                new Fixture(new PhysShapeCircle(.1f, offset ? new Vector2(.25f, -.125f) : Vector2.Zero), 1, 1, true), body: body);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetSleepingAllowed(uid, body, false);
            physics.SetLinearDamping(uid, body, 0);
            physics.SetAngularDamping(uid, body, 0);
            return (uid, body, entities.GetComponent<TransformComponent>(uid));
        }
        var resting = Spawn(new EntityCoordinates(grid, new Vector2(44.48584f, 26.044922f)), true);
        var free = Spawn(new EntityCoordinates(map.Uid, new Vector2(-100, -100)), false);
        var moving = Spawn(new EntityCoordinates(map.Uid, new Vector2(-200, -200)), true);
        physics.SetFixedRotation(moving.Uid, false, body: moving.Body);
        physics.SetLinearVelocity(moving.Uid, Vector2.UnitX, body: moving.Body);
        physics.SetAngularVelocity(moving.Uid, 2, body: moving.Body);
        physics.Update(1f / 30);
        Assert.That(resting.Transform.ParentUid, Is.EqualTo(grid.Owner));
        Assert.That(resting.Transform.GridUid, Is.EqualTo(grid.Owner));
        var local = resting.Transform.LocalPosition;
        var rotation = resting.Transform.LocalRotation;
        var freePosition = free.Transform.LocalPosition;
        var movingPosition = moving.Transform.LocalPosition;
        var movingRotation = moving.Transform.LocalRotation;
        var originalWorld = transform.GetWorldPosition(resting.Transform);
        var extraLocalMoves = 0;
        void OnMove(ref MoveEvent ev)
        {
            if (ev.Sender == resting.Uid || ev.Sender == free.Uid) extraLocalMoves++;
        }
        transform.OnGlobalMoveEvent += OnMove;
        try
        {
            for (var i = 0; i < 20; i++)
            {
                transform.SetLocalPositionRotation(grid, new Vector2(2000 + i, -22000 - i), new Angle(2.413 + .02 * i));
                var beforePhysics = extraLocalMoves;
                physics.Update(1f / 30);
                Assert.That(resting.Transform.ParentUid, Is.EqualTo(grid.Owner), "The fixture must remain on its tiled parent grid.");
                Assert.That(resting.Transform.GridUid, Is.EqualTo(grid.Owner));
                Assert.That(extraLocalMoves, Is.EqualTo(beforePhysics), "The solver must not emit extra local moves for stationary bodies.");
                Assert.That(resting.Transform.LocalPosition, Is.EqualTo(local));
                Assert.That(resting.Transform.LocalRotation, Is.EqualTo(rotation));
                Assert.That(free.Transform.LocalPosition, Is.EqualTo(freePosition));
            }
        }
        finally { transform.OnGlobalMoveEvent -= OnMove; }
        Assert.Multiple(() =>
        {
            Assert.That(transform.GetWorldPosition(resting.Transform), Is.Not.EqualTo(originalWorld), "The parent still carries the stationary child.");
            Assert.That(resting.Body.LinearVelocity, Is.EqualTo(Vector2.Zero));
            Assert.That(free.Body.LinearVelocity, Is.EqualTo(Vector2.Zero));
            Assert.That(moving.Body.LocalCenter, Is.Not.EqualTo(Vector2.Zero));
            Assert.That(moving.Transform.LocalPosition, Is.Not.EqualTo(movingPosition), "Nonzero displacement must still be simulated.");
            Assert.That(moving.Transform.LocalRotation, Is.Not.EqualTo(movingRotation), "Nonzero COM rotation must still be simulated.");
            Assert.That(moving.Body.LinearVelocity, Is.EqualTo(Vector2.UnitX));
            Assert.That(moving.Body.AngularVelocity, Is.EqualTo(2));
        });
    }

}
