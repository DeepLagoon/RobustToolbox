using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsComponentCandidateTests : RobustIntegrationTest
{
    [TestCase(false, false, false, false)]
    [TestCase(true, false, false, false)]
    [TestCase(false, true, false, false)]
    [TestCase(true, true, false, false)]
    [TestCase(false, false, true, false)]
    [TestCase(true, false, true, false)]
    [TestCase(false, true, true, false)]
    [TestCase(true, true, true, false)]
    [TestCase(false, true, true, true)]
    [TestCase(true, true, true, true)]
    public async Task SharedCandidateListsPreserveRecipientStatesOwnerAndComponentRemoval(
        bool asyncPvs, bool commonStates, bool advanceAck, bool pendingFull)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(4);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            server.CfgMan.SetCVar(PvsCommonStateCVars.Enabled, commonStates);
            var map = server.System<SharedMapSystem>().CreateMap();
            foreach (var session in sessions)
            {
                var viewer = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                server.PlayerMan.SetAttachedEntity(session, viewer);
                server.PlayerMan.JoinGame(session);
            }
            target = sessions[0].AttachedEntity!.Value;
            server.EntMan.AddComponent<PhysicsComponent>(target);
            server.System<SharedPhysicsSystem>().SetBodyType(target, BodyType.Kinematic);
            server.EntMan.AddComponent<CandidateOwnerComponent>(target);
            var recipient = server.EntMan.AddComponent<CandidateRecipientComponent>(target);
            recipient.Denied = sessions[3].Name;
        });
        await server.WaitRunTicks(30);
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            pvs.CacheSessionData(sessions);
            var recipient = em.GetComponent<CandidateRecipientComponent>(target);
            recipient.Value = "updated";
            em.Dirty(target, recipient);
            em.Dirty(target, em.GetComponent<CandidateOwnerComponent>(target));
            em.Dirty(target, em.GetComponent<TransformComponent>(target));
            em.Dirty(target, em.GetComponent<PhysicsComponent>(target));
            var meta = em.GetComponent<MetaDataComponent>(target);
            var tick = server.ResolveDependency<IGameTiming>().CurTick;
            var sharedBaseline = advanceAck ? tick - 1 : GameTick.Zero;
            foreach (var session in sessions)
            {
                var data = pvs.PlayerData[session];
                // The live path retains the previous FromTick until the next worker
                // updates the recipient. Cache preparation must use the CURRENT ACK.
                data.FromTick = GameTick.Zero;
                data.LastReceivedAck = sharedBaseline;
                data.RequestedFull = pendingFull;
                data.QueuedAck = pendingFull;
            }
            Prepare();
            var ranges = (IDictionary)Field("_candidateRanges");
            Assert.That(ranges.Contains(target), Is.True, "This test must exercise the shared filter.");
            var shared = (IDictionary)Field("_commonStates");
            Assert.That(shared.Count, commonStates ? Is.GreaterThan(0) : Is.Zero);
            IComponentState? commonTransform = null;
            IComponentState? commonPhysics = null;
            var transformsByBaseline = new Dictionary<GameTick, IComponentState?>();
            var physicsByBaseline = new Dictionary<GameTick, IComponentState?>();
            try
            {
                foreach (var session in sessions)
                {
                    // Healthy and delayed receivers take different iteration paths.
                    foreach (var baseline in new[] { tick - 1, GameTick.Zero })
                    {
                        var state = (EntityState)Call("GetEntityState", session, target, baseline, meta, null)!;
                        try
                        {
                            var transformId = em.ComponentFactory.GetRegistration<TransformComponent>().NetID!.Value;
                            if (commonStates && (baseline == sharedBaseline || pendingFull && baseline == GameTick.Zero))
                            {
                                var transform = state.ComponentChanges.Value.Single(c => c.NetID == transformId).State;
                                if (transformsByBaseline.TryGetValue(baseline, out var previousTransform))
                                    Assert.That(transform, Is.SameAs(previousTransform));
                                transformsByBaseline[baseline] = transform;
                                if (baseline == sharedBaseline) commonTransform = transform;
                                var physics = state.ComponentChanges.Value.Select(c => c.State)
                                    .OfType<PhysicsComponentState>().Single();
                                if (physicsByBaseline.TryGetValue(baseline, out var previousPhysics))
                                    Assert.That(physics, Is.SameAs(previousPhysics));
                                physicsByBaseline[baseline] = physics;
                                if (baseline == sharedBaseline) commonPhysics = physics;
                            }
                            var values = state.ComponentChanges.Value.Select(x => x.State).OfType<CandidateState>().ToArray();
                            Assert.That(values.Count(x => x.Value == "owner"), Is.EqualTo(session == sessions[0] ? 1 : 0));
                            Assert.That(values.Count(x => x.Value == "updated:" + session.Name),
                                Is.EqualTo(session == sessions[3] ? 0 : 1));
                        }
                        finally { Call("ReturnEntityState", state); }
                    }
                }

                if (commonStates)
                {
                    // Same-tick writes do not advance LastModifiedTick. They must still
                    // bypass an already populated native snapshot.
                    server.System<SharedTransformSystem>().SetLocalPosition(target, new Vector2(2, 0));
                    var changed = (EntityState)Call("GetEntityState", sessions[0], target, sharedBaseline, meta, null)!;
                    try
                    {
                        var transform = changed.ComponentChanges.Value.Select(c => c.State).OfType<TransformComponentState>().Single();
                        Assert.That(transform.LocalPosition, Is.EqualTo(new Vector2(2, 0)));
                        Assert.That(transform, Is.Not.SameAs(commonTransform));
                    }
                    finally { Call("ReturnEntityState", changed); }

                    var body = em.GetComponent<PhysicsComponent>(target);
                    var modified = body.LastModifiedTick;
                    // This serialization-only body has no fixtures to wake. Change the
                    // networked value without asking the collision system to activate it.
                    Assert.That(server.System<SharedPhysicsSystem>().SetLinearVelocity(target,
                        new Vector2(3, 4), wakeBody: false, body: body), Is.True);
                    Assert.That(body.LinearVelocity, Is.EqualTo(new Vector2(3, 4)));
                    Assert.That(body.LastModifiedTick, Is.EqualTo(modified), "Exercise a mutation within the same dirty tick.");
                    var changedPhysics = (EntityState)Call("GetEntityState", sessions[0], target, sharedBaseline, meta, null)!;
                    try
                    {
                        var physics = changedPhysics.ComponentChanges.Value.Select(c => c.State)
                            .OfType<PhysicsComponentState>().Single();
                        Assert.That(physics.LinearVelocity, Is.EqualTo(new Vector2(3, 4)));
                        Assert.That(physics, Is.Not.SameAs(commonPhysics));
                    }
                    finally { Call("ReturnEntityState", changedPhysics); }
                }

                if (commonStates && advanceAck)
                {
                    // A forced dirty field changes the delta mask without changing the
                    // native input values or LastModifiedTick. Such a snapshot is stale.
                    var xform = em.GetComponent<TransformComponent>(target);
                    xform.LastUnclassifiedDirty = sharedBaseline;
                    Array.Fill(xform.LastModifiedFields, sharedBaseline);
                    var fields = em.ComponentFactory.GetRegistration<TransformComponent>().NetworkedFieldLookup;
                    xform.LastModifiedFields[fields[nameof(TransformComponent.LocalPosition)]] = tick;
                    Call("ClearComponentCandidates");
                    Prepare();
                    var first = (EntityState)Call("GetEntityState", sessions[0], target, sharedBaseline, meta, null)!;
                    TransformComponentDeltaState previousDelta;
                    try
                    {
                        previousDelta = first.ComponentChanges.Value.Select(c => c.State)
                            .OfType<TransformComponentDeltaState>().Single();
                    }
                    finally { Call("ReturnEntityState", first); }
                    var beforeDirty = xform.LastModifiedTick;
                    em.DirtyField(target, xform, nameof(TransformComponent.LocalRotation));
                    Assert.That(xform.LastModifiedTick, Is.EqualTo(beforeDirty));
                    var forced = (EntityState)Call("GetEntityState", sessions[1], target, sharedBaseline, meta, null)!;
                    try
                    {
                        var delta = forced.ComponentChanges.Value.Select(c => c.State)
                            .OfType<TransformComponentDeltaState>().Single();
                        Assert.That(delta, Is.Not.SameAs(previousDelta));
                        Assert.That(delta.ChangedFields & (1UL << fields[nameof(TransformComponent.LocalRotation)]), Is.Not.Zero);
                    }
                    finally { Call("ReturnEntityState", forced); }
                }

                // Structural changes after preparation must not hide a new network component.
                em.AddComponent<CandidateLateComponent>(target);
                var added = (EntityState)Call("GetEntityState", sessions[0], target, tick - 1, meta, null)!;
                try
                {
                    Assert.That(added.ComponentChanges.Value.Select(x => x.State).OfType<CandidateState>()
                        .Select(x => x.Value), Does.Contain("late"));
                }
                finally { Call("ReturnEntityState", added); }

                // A component removal must enumerate the complete current allowed list.
                var ownerId = em.ComponentFactory.GetRegistration<CandidateOwnerComponent>().NetID!.Value;
                var recipientId = em.ComponentFactory.GetRegistration<CandidateRecipientComponent>().NetID!.Value;
                em.RemoveComponent<CandidateOwnerComponent>(target);
                Prepare();
                var removed = (EntityState)Call("GetEntityState", sessions[0], target, tick - 1, meta, null)!;
                try
                {
                    Assert.That(removed.NetComponents, Does.Not.Contain(ownerId));
                    Assert.That(removed.NetComponents, Does.Contain(recipientId));
                    Assert.That(removed.NetComponents!.Count, Is.EqualTo(meta.NetComponents.Count));
                }
                finally { Call("ReturnEntityState", removed); }
            }
            finally
            {
                Call("ClearComponentCandidates");
                Assert.That(ranges.Count, Is.Zero);
                Assert.That(((IList)Field("_candidateComponents")).Count, Is.Zero);
                Assert.That(shared.Count, Is.Zero);
            }

            void Prepare() => Call("BeforeSerializeStates");
            object Field(string name) => typeof(PvsSystem).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
            object? Call(string name, params object?[] args) => typeof(PvsSystem)
                .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pvs, args);
        });
    }
}

[RegisterComponent, NetworkedComponent]
public sealed partial class CandidateOwnerComponent : Component
{
    public override bool SendOnlyToOwner => true;
}

[RegisterComponent, NetworkedComponent]
public sealed partial class CandidateLateComponent : Component;

[RegisterComponent, NetworkedComponent]
public sealed partial class CandidateRecipientComponent : Component
{
    public override bool SessionSpecific => true;
    public string Value = "initial";
    public string Denied = "";
}

[Serializable, NetSerializable]
public sealed class CandidateState(string value) : IComponentState
{
    public readonly string Value = value;
}

public sealed class CandidateTestSystem : EntitySystem
{
    public override void Initialize()
    {
        SubscribeLocalEvent<CandidateOwnerComponent, ComponentGetState>((EntityUid _, CandidateOwnerComponent _, ref ComponentGetState ev) =>
            ev.State = new CandidateState("owner"));
        SubscribeLocalEvent<CandidateLateComponent, ComponentGetState>((EntityUid _, CandidateLateComponent _, ref ComponentGetState ev) =>
            ev.State = new CandidateState("late"));
        SubscribeLocalEvent<CandidateRecipientComponent, ComponentGetState>((EntityUid _, CandidateRecipientComponent comp, ref ComponentGetState ev) =>
            ev.State = new CandidateState(comp.Value + ":" + ev.Player?.Name));
        SubscribeLocalEvent<CandidateRecipientComponent, ComponentGetStateAttemptEvent>((EntityUid _, CandidateRecipientComponent comp, ref ComponentGetStateAttemptEvent ev) =>
            ev.Cancelled = ev.Player?.Name == comp.Denied);
    }
}
