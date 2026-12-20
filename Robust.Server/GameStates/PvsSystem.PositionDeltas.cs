using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    // The game thread builds the index before issuing jobs and clears it after joining them.
    // Workers only publish a reference to an array-backed, read-only snapshot within a slot.
    private readonly Dictionary<EntityUid, PositionSlot> _positionDeltas = new();

    private struct PositionSlot(TransformComponent transform, int count)
    {
        public readonly TransformComponent Transform = transform;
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
        if (_candidateTick != _gameTiming.CurTick || !CullingEnabled || _detailPvs || HasCommonComponentStates)
            return;

        // Only one dirty component across the whole candidate window. Never reuse a
        // recipient-specific result or hand an array to the mutable grid page builder.
        foreach (var (uid, range) in _candidateRanges)
        {
            if (range.Count == 1 && _candidateComponents[range.Start].Value is TransformComponent transform &&
                !HasComp<MapGridComponent>(uid))
                _positionDeltas.Add(uid, new PositionSlot(transform, range.Total));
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

    private EntityState? GetPositionDelta(PvsSession session, EntityUid uid, MetaDataComponent meta, GameTick baseline)
    {
        ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_positionDeltas, uid);
        if (Unsafe.IsNullRef(ref slot) || slot.Count != meta.NetComponents.Count ||
            meta.LastComponentRemoved > baseline || meta.LastModifiedTick > baseline)
            return GetChangedEntityState(session.Session, uid, baseline, meta);

        var cached = Volatile.Read(ref slot.State);
        if (cached != null && CanReusePosition(cached, meta, slot.Transform, baseline))
            return cached;

        var state = GetChangedEntityState(session.Session, uid, baseline, meta);
        if (cached == null && state != null && state.NetComponents == null &&
            state.ComponentChanges.Value is List<ComponentChange> { Count: 1 } changes &&
            changes[0] is { State: TransformComponentDeltaState { ChangedFields: PositionOnly } } change &&
            meta.NetComponents.TryGetValue(change.NetID, out var component) && ReferenceEquals(component, slot.Transform))
        {
            // The first worker returns its original list to the pool before other workers finish.
            var snapshot = new EntityState(state.NetEntity, new[] { change }, state.EntityLastModified);
            Interlocked.CompareExchange(ref slot.State, snapshot, null);
        }

        return state;
    }

    private const ulong PositionOnly = 1UL << SharedTransformSystem.TransformLocalPositionIndex;

    private static bool CanReusePosition(EntityState cached, MetaDataComponent meta, TransformComponent transform,
        GameTick baseline)
    {
        var change = ((ComponentChange[]) cached.ComponentChanges.Value)[0];
        // An older ACK may also require rotation, a parent, or a full state. Recheck
        // the actual position as its value can change twice within a single tick.
        return meta.NetEntity == cached.NetEntity && meta.EntityLastModifiedTick == cached.EntityLastModified &&
            transform.NetSyncEnabled && transform.Initialized && !transform.Deleted &&
            !transform.SessionSpecific && !transform.SendOnlyToOwner &&
            transform.LastModifiedTick == change.LastModifiedTick && transform.CreationTick < baseline &&
            Robust.Shared.GameObjects.EntityManager.GetModifiedAspects(transform, baseline) == PositionOnly &&
            Unsafe.BitCast<Vector2, ulong>(transform.LocalPosition) ==
            Unsafe.BitCast<Vector2, ulong>(((TransformComponentDeltaState) change.State!).LocalPosition);
    }
}
