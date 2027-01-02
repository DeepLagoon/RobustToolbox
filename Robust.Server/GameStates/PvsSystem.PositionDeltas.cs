using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    // The game thread builds the index before issuing jobs and clears it after joining them.
    // Workers only publish a reference to an array-backed, read-only snapshot within a slot.
    private readonly Dictionary<EntityUid, PositionSlot> _positionDeltas = new();

    private struct PositionSlot(TransformComponent transform, int count, PhysicsComponent? body = null)
    {
        public readonly TransformComponent Transform = transform;
        public readonly PhysicsComponent? Body = body;
        public readonly int Count = count;
        public EntityState? State;
    }

    // A few hundred position deltas fill roughly one staging block. Below this
    // level index construction costs as much as the few snapshots it replaces.
    internal const int LargeStateEntityCount = 256;

    internal static bool HasLargeDeltas(PvsSession[] sessions)
    {
        // AddForcedEntities resets the budget on each worker. Read last frame's
        // counts before dispatch. One recipient's full resync is not a crowd.
        var viewers = 0;
        foreach (var session in sessions)
        {
            if (session.Budget.DirtyCount >= LargeStateEntityCount && ++viewers >= CandidateMinimumViewers)
                return true;
        }

        return false;
    }

    private void PreparePositionDeltas()
    {
        // При выборочном замере обработчиков нужен обычный вызов для каждого получателя.
        if (_candidateTick != _gameTiming.CurTick || !CullingEnabled ||
            _detailPvs && _componentSampleSession >= 0 || HasCommonComponentStates)
            return;

        // За окно ACK могли измениться только координаты и физика. Для гридов
        // список ещё меняется при разбиении на страницы, их здесь пропускаем.
        foreach (var (uid, range) in _candidateRanges)
        {
            if (range.Count is < 1 or > 2)
                continue;

            var first = _candidateComponents[range.Start].Value;
            var second = range.Count == 2 ? _candidateComponents[range.Start + 1].Value : null;
            var transform = first as TransformComponent ?? second as TransformComponent;
            var body = second as PhysicsComponent ?? first as PhysicsComponent;
            if (transform != null && (range.Count == 1 || body != null) && !HasComp<MapGridComponent>(uid))
                _positionDeltas.Add(uid, new PositionSlot(transform, range.Total, body));
        }

        // Global overrides are outside the spatial scan. Only consider the two mandatory
        // components here, so no additional networked component can be skipped.
        var globals = CollectionsMarshal.AsSpan(_cachedGlobalOverride);
        for (var i = 0; i < globals.Length && i < CandidateEntityLimit && _positionDeltas.Count < CandidateEntityLimit; i++)
        {
            ref var ent = ref globals[i];
            var meta = ent.Meta;
            if (meta.EntityLastModifiedTick > _candidateFromTick && meta.NetComponents.Count == 2 &&
                meta.NetSyncEnabled && meta.LastModifiedTick <= _candidateFromTick &&
                _xformQuery.TryGetComponent(ent.Uid, out var transform) && !HasComp<MapGridComponent>(ent.Uid))
                _positionDeltas.TryAdd(ent.Uid, new PositionSlot(transform, 2));
        }
    }

    // Вызов из обхода чанка после проверки видимости, ACK и входа в PVS.
    // При отложенных обновлениях и исчерпании бюджета нужно проверить ещё и родителя.
    internal EntityState? GetVisibleMovement(PvsSession session, EntityUid uid, MetaDataComponent meta, in PvsData data)
    {
        var baseline = session.FromTick;
        if (_positionDeltas.Count == 0 || _updateLimit != 0 || session.PendingUpdates.Count != 0 ||
            session.Budget.EntryBytesExhausted || session.Grids.Deferred > 0 ||
            data.LastSeen == GameTick.Zero || baseline < _candidateFromTick ||
            meta.EntityLifeStage < EntityLifeStage.Initialized)
            return null;

        ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_positionDeltas, uid);
        if (Unsafe.IsNullRef(ref slot) || slot.Count != meta.NetComponents.Count ||
            meta.LastComponentRemoved > baseline || meta.LastModifiedTick > baseline)
            return null;

        var cached = Volatile.Read(ref slot.State);
        return cached != null && CanReusePosition(cached, meta, in slot, baseline) ? cached : null;
    }

    private EntityState? GetPositionDelta(PvsSession session, EntityUid uid, MetaDataComponent meta, GameTick baseline)
    {
        ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_positionDeltas, uid);
        if (Unsafe.IsNullRef(ref slot) || slot.Count != meta.NetComponents.Count ||
            meta.LastComponentRemoved > baseline || meta.LastModifiedTick > baseline)
            return GetChangedEntityState(session.Session, uid, baseline, meta, _detailPvs ? session : null);

        var cached = Volatile.Read(ref slot.State);
        if (cached != null && CanReusePosition(cached, meta, in slot, baseline))
            return cached;

        var state = GetChangedEntityState(session.Session, uid, baseline, meta, _detailPvs ? session : null);
        if (cached == null && state != null && state.NetComponents == null &&
            state.ComponentChanges.Value is List<ComponentChange> changes &&
            CanPublishMovement(changes, meta, in slot, baseline))
        {
            // The first worker returns its original list to the pool before other workers finish.
            var snapshot = new EntityState(state.NetEntity, changes.ToArray(), state.EntityLastModified);
            if (Interlocked.CompareExchange(ref slot.State, snapshot, null) == null)
                _movementPayloads.Register(snapshot);
        }

        return state;
    }

    private const ulong PositionOnly = 1UL << SharedTransformSystem.TransformLocalPositionIndex;

    private const ulong VelocityOnly = 1UL << PhysicsComponentDeltaState.LinearVelocityIndex;

    private static bool CanPublishMovement(List<ComponentChange> changes, MetaDataComponent meta,
        in PositionSlot slot, GameTick baseline)
    {
        if (changes.Count is < 1 or > 2)
            return false;

        var index = changes[0].State is TransformComponentDeltaState ? 0 : 1;
        if (index >= changes.Count || changes[index].State is not TransformComponentDeltaState { ChangedFields: PositionOnly } ||
            !meta.NetComponents.TryGetValue(changes[index].NetID, out var transform) || !ReferenceEquals(transform, slot.Transform))
            return false;

        if (changes.Count == 1)
            return slot.Body == null || slot.Body.LastModifiedTick <= baseline;

        var velocity = changes[1 - index];
        return velocity.State is PhysicsComponentDeltaState { ChangedFields: VelocityOnly } &&
            meta.NetComponents.TryGetValue(velocity.NetID, out var body) && ReferenceEquals(body, slot.Body);
    }

    private static bool CanReusePosition(EntityState cached, MetaDataComponent meta, in PositionSlot slot,
        GameTick baseline)
    {
        var transform = slot.Transform;
        var changes = (ComponentChange[]) cached.ComponentChanges.Value;
        var index = changes[0].State is TransformComponentDeltaState ? 0 : 1;
        var change = changes[index];
        if (slot.Body is { } body)
        {
            // У части получателей изменение скорости уже подтверждено.
            if (changes.Length == 1)
            {
                if (body.LastModifiedTick > baseline)
                    return false;
            }
            else
            {
                var velocity = changes[1 - index];
                if (body.LastModifiedTick <= baseline || body.LastModifiedTick != velocity.LastModifiedTick ||
                    body.CreationTick >= baseline || !body.NetSyncEnabled || !body.Initialized || body.Deleted ||
                    body.SessionSpecific || body.SendOnlyToOwner ||
                    Robust.Shared.GameObjects.EntityManager.GetModifiedAspects(body, baseline) != VelocityOnly ||
                    Unsafe.BitCast<Vector2, ulong>(body.LinearVelocity) !=
                    Unsafe.BitCast<Vector2, ulong>(((PhysicsComponentDeltaState) velocity.State!).LinearVelocity))
                    return false;
            }
        }
        // An older ACK may also require rotation, a parent, or a full state. Recheck
        // the actual position as its value can change twice within a single tick.
        return meta.NetEntity == cached.NetEntity && meta.EntityLastModifiedTick == cached.EntityLastModified &&
            transform.NetSyncEnabled && transform.Initialized && !transform.Deleted &&
            !transform.SessionSpecific && !transform.SendOnlyToOwner &&
            transform.LastModifiedTick == change.LastModifiedTick && transform.LastModifiedTick > baseline &&
            transform.CreationTick < baseline &&
            Robust.Shared.GameObjects.EntityManager.GetModifiedAspects(transform, baseline) == PositionOnly &&
            Unsafe.BitCast<Vector2, ulong>(transform.LocalPosition) ==
            Unsafe.BitCast<Vector2, ulong>(((TransformComponentDeltaState) change.State!).LocalPosition);
    }
}
