using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains functions for adding entities to a the collections of entities that are getting sent to
// a player this tick..
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Iterate over chunks that are visible to a player and add entities to the game-state.
    /// </summary>
    private void AddPvsChunks(PvsSession pvsSession)
    {
        foreach (var (chunk, distance) in CollectionsMarshal.AsSpan(pvsSession.Chunks))
        {
            AddPvsChunk(chunk, distance, pvsSession);
        }
    }

    /// <summary>
    /// Add all entities on a given PVS chunk to a clients game-state.
    /// </summary>
    private void AddPvsChunk(PvsChunk chunk, float distance, PvsSession session)
    {
        // Each root nodes should simply be a map or a grid entity.
        DebugTools.Assert(Exists(chunk.Root), $"Chunk root does not exist!");
        DebugTools.Assert(Exists(chunk.Map), $"Map does not exist!.");
        DebugTools.Assert(HasComp<MapComponent>(chunk.Root) || HasComp<MapGridComponent>(chunk.Root));

        var fromTick = session.FromTick;
        var mask = session.VisMask;

        // Send the map.
        if (!AddEntity(session, chunk.Map, fromTick))
            return;

        // Send the grid
        if (chunk.Map.Owner != chunk.Root.Owner && !AddEntity(session, chunk.Root, fromTick))
            return;

        // Get the number of entities to send (i.e., basic LOD restrictions)
        // We add chunk-size here so that its consistent with the normal PVS range setting.
        // I.e., distance here is the Chebyshev distance to the centre of each chunk, but the normal pvs range only
        // required that the chunk be touching the box, not the centre.
        var count = distance <=  (_viewSize + ChunkSize) / 2
            ? chunk.Contents.Count
            : chunk.LodCounts[0];

        // Send entities on the chunk.
        var span = CollectionsMarshal.AsSpan(chunk.Contents)[..count];
        var metadata = _metadataMemory.GetSpan();
        var sessionData = session.DataMemory;
        var currentTick = _gameTiming.CurTick;
        var previousTick = session.LastSerializedTick;
        var requestedFull = session.RequestedFull;
        var toSend = session.ToSend!;
        var sameFrame = _frameSnapshots && fromTick >= _candidateFromTick &&
            previousTick != GameTick.Zero && session.PendingUpdates.Count == 0;
        foreach (ref var ent in span)
        {
            ref var meta = ref metadata[ent.Ptr.Index];
            meta.Validate(ent.Meta);
            if ((mask & meta.VisMask) != meta.VisMask)
                continue;

            ref var data = ref sessionData.GetRef(ent.Ptr.Index);
            if (data.LastSeen == currentTick)
                continue;

            // Both unchanged entities and validated movement snapshots still enter
            // the same send and ACK history. Only movement consumes a dirty update.
            if (meta.LifeStage >= EntityLifeStage.Initialized
                && meta.LifeStage < EntityLifeStage.Terminating
                && IsContinuouslyVisible(in data, fromTick, previousTick, requestedFull))
            {
                if (meta.LastModifiedTick > fromTick)
                {
                    var movement = sameFrame && !session.Budget.EntryBytesExhausted && session.Grids.Deferred == 0
                        ? _movementPayloads.ForBaseline(ent.Meta, fromTick)
                        : null;
                    movement ??= GetVisibleMovement(session, ent.Uid, ent.Meta, in data);
                    if (movement == null)
                    {
                        AddEntity(session, ref ent, ref meta, ref data, fromTick);
                        continue;
                    }

                    session.States.Add(movement);
                    session.Budget.DirtyCount++;
                }
                session.PreviousVisibleCount++;
                data.LastSeen = currentTick;
                toSend.Add(ent.Ptr);
                continue;
            }

            AddEntity(session, ref ent, ref meta, ref data, fromTick);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanReuseEntityVisibility(ref PvsData data, GameTick modified, GameTick fromTick,
        GameTick previousTick, bool requestedFull)
    {
        return modified <= fromTick && IsContinuouslyVisible(in data, fromTick, previousTick, requestedFull);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsContinuouslyVisible(in PvsData data, GameTick fromTick, GameTick previousTick, bool requestedFull)
    {
        return !requestedFull && data.EntityLastAcked == fromTick
            && data.LastSeen == previousTick && data.LastLeftView < fromTick;
    }

    /// <summary>
    /// Attempt to add an entity to the to-send lists, while respecting pvs budgets.
    /// </summary>
    /// <returns>Returns false if the entity would exceed the client's PVS budget.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddEntity(PvsSession session, ref PvsChunk.ChunkEntity ent, ref PvsMetadata meta,
        GameTick fromTick)
    {
        ref var data = ref session.DataMemory.GetRef(ent.Ptr.Index);
        AddEntity(session, ref ent, ref meta, ref data, fromTick);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddEntity(PvsSession session, ref PvsChunk.ChunkEntity ent, ref PvsMetadata meta,
        ref PvsData data, GameTick fromTick)
    {
        DebugTools.Assert(fromTick < _gameTiming.CurTick);

        if (data.LastSeen == _gameTiming.CurTick)
            return;

        if (meta.LifeStage >= EntityLifeStage.Terminating)
        {
            Log.Error($"Attempted to send deleted entity: {ToPrettyString(ent.Uid)}, Meta lifestage: {ent.Meta.EntityLifeStage}, PVS lifestage: {meta.LifeStage}.\n{Environment.StackTrace}");
            return;
        }

        TryAddEntityState(session, ent.Uid, ent.Meta, ent.Ptr, ref data, meta.LastModifiedTick, fromTick);
    }

    /// <summary>
    /// Attempt to add an entity to the to-send lists, while respecting pvs budgets.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AddEntity(PvsSession session, Entity<MetaDataComponent> entity, GameTick fromTick)
    {
        DebugTools.Assert(fromTick < _gameTiming.CurTick);
        ref var data = ref session.DataMemory.GetRef(entity.Comp.PvsData.Index);

        if (data.LastSeen == _gameTiming.CurTick)
            return true;

        var (uid, meta) = entity;

        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (meta == null)
        {
            Log.Error($"Encountered null metadata in EntityData. Entity: {ToPrettyString(uid)}");
            return false;
        }

        if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
        {
            // This can happen if some entity was some removed from it's parent while that parent was being deleted.
            // As a result the entity was marked for deletion but was never actually properly deleted.

            bool queued;
            lock (_toDelete)
            {
                queued = EntityManager.IsQueuedForDeletion(uid) || _toDelete.Contains(uid);
                if (!queued)
                    _toDelete.Add(uid);
            }

            var rep = new EntityStringRepresentation(entity);
            Log.Error($"Attempted to add a deleted entity to PVS send set: '{rep}'. Deletion queued: {queued}. Trace:\n{Environment.StackTrace}");
            return false;
        }

        return TryAddEntityState(session, uid, meta, meta.PvsData, ref data, meta.EntityLastModifiedTick, fromTick);
    }

    // Fifty entities can still contain many MiB. Keep their creation states atomic and the wire protocol unchanged.
    internal const int EntryStateByteBudget = 32 * 1024;

    private bool TryAddEntityState(PvsSession session, EntityUid uid, MetaDataComponent meta,
        PvsIndex index, ref PvsData data, GameTick modified, GameTick fromTick)
    {
        // An incremental loader can attach an allocation before component startup.
        // It must not enter the client's known set until initialization completes.
        if (meta.EntityLifeStage < EntityLifeStage.Initialized)
            return false;
        if (data.LastSeen == _gameTiming.CurTick)
            return true;

        // Most visible entities are unchanged. Keep this path on the cached PVS data: no
        // transform lookups, state construction or size serialization for each client/tick.
        if (CanReuseEntityVisibility(ref data, modified, fromTick, session.LastSerializedTick, session.RequestedFull))
        {
            session.PreviousVisibleCount++;
            data.LastSeen = _gameTiming.CurTick;
            session.ToSend!.Add(index);
            return true;
        }

        // Preserve normal handling of parents outside PVS. Only defer a dependent when its
        // parent was explicitly postponed by this tick's byte budget.
        if (session.Budget.EntryBytesExhausted || session.Grids.Deferred > 0)
        {
            if (data.ByteDeferredTick == _gameTiming.CurTick)
                return false;
            var parent = FrameTransform(uid).ParentUid;
            if (parent.IsValid() && _metaQuery.TryGetComponent(parent, out var parentMeta)
                && session.DataMemory.Read(parentMeta.PvsData.Index).ByteDeferredTick == _gameTiming.CurTick)
            {
                data.ByteDeferredTick = _gameTiming.CurTick;
                return false;
            }
        }

        // Do not materialize thousands of tile arrays only to discard them.
        if (session.Grids.Deferred > 0 && data.EntityLastAcked == GameTick.Zero && HasComp<MapGridComponent>(uid))
        {
            data.ByteDeferredTick = _gameTiming.CurTick;
            session.Grids.Deferred++;
            return false;
        }

        // Look up a held baseline at most once. A session with no deferred
        // updates need not probe a dictionary for each changed entity.
        PendingPvsUpdate pending = default;
        var heldUpdate = session.PendingUpdates.Count != 0 && session.PendingUpdates.TryGetValue(index, out pending);
        var stateBaseline = heldUpdate ? pending.Baseline : fromTick;
        if (_updateLimit != 0 && DeferKnownUpdate(session, uid, index, ref data, modified,
                stateBaseline, heldUpdate, in pending))
            return true;
        // The global ACK can outlive the visibility history. A continuously visible
        // entity already acknowledged since its last departure is not a new entry.
        // Keep sending changes from its last proven baseline until an exact ACK.
        if (data.EntityLastAcked < fromTick && !heldUpdate &&
            data.LastSeen == session.LastSerializedTick && data.LastLeftView < data.EntityLastAcked)
            stateBaseline = data.EntityLastAcked;

        var (entered, exceeded) = IsEnteringPvsRange(ref data,
            session.RequestedFull ? GameTick.Zero : stateBaseline, session.LastSerializedTick, ref session.Budget);
        if (exceeded)
        {
            if (entered && session.Budget.EntryBytesExhausted)
                data.ByteDeferredTick = _gameTiming.CurTick;
            return false;
        }

        EntityState? state = null;
        var builtState = session.RequestedFull || entered || modified > stateBaseline;
        if (session.RequestedFull || (entered && data.EntityLastAcked == GameTick.Zero
            && session.FullResyncTick != GameTick.Zero && meta.CreationTick <= session.FullResyncTick))
            state = GetFullEntityState(session.Session, uid, meta, _detailPvs ? session : null);
        else if (entered)
            state = GetEntityStateCore(session.Session, uid, data.EntityLastAcked, meta,
                _detailPvs ? session : null, omitEmpty: false, reentry: data.EntityLastAcked != GameTick.Zero);
        else if (modified > stateBaseline)
            state = _positionDeltas.Count != 0 && stateBaseline >= _candidateFromTick
                ? GetPositionDelta(session, uid, meta, stateBaseline)
                : GetChangedEntityState(session.Session, uid, stateBaseline, meta, _detailPvs ? session : null);

        if (state != null && entered && session.Budget.EntryBytesLimit > 0)
        {
            long bytes;
            try
            {
                bytes = PvsStateSizeCounter.Measure(_serializer, state);
            }
            catch
            {
                ReturnEntityState(state);
                throw;
            }

            // Allow a single oversized entity so indivisible component states always make progress.
            if (session.Budget.EntryBytes > 0 && bytes > session.Budget.EntryBytesLimit - session.Budget.EntryBytes)
            {
                session.Budget.EntryBytesExhausted = true;
                data.ByteDeferredTick = _gameTiming.CurTick;
                ReturnEntityState(state);
                return false;
            }
            session.Budget.EntryBytes += bytes;
        }

        if (state != null && HasComp<MapGridComponent>(uid) &&
            !BudgetGrid(session, uid, ref state, data.EntityLastAcked == GameTick.Zero))
        {
            data.ByteDeferredTick = _gameTiming.CurTick;
            ReturnEntityState(state);
            return false;
        }

        // Deferred entities must not enter send/ACK history. Their old per-entity baseline retains all changes.
        if (data.LastSeen == session.LastSerializedTick)
            session.PreviousVisibleCount++;
        data.LastSeen = _gameTiming.CurTick;
        session.ToSend!.Add(index);
        if (builtState)
        {
            // Empty recipient-filtered updates consumed this budget before the
            // allocation optimization too. Preserve scheduling and held ACKs.
            session.Budget.DirtyCount++;
            if (heldUpdate && pending.Sent == GameTick.Zero)
                session.PendingUpdates[index] = pending with { Sent = _gameTiming.CurTick };
            if (state != null)
            {
                if (session.RequestedFull || entered || !state.Empty)
                    session.States.Add(state);
                else
                    ReturnEntityState(state);
            }
        }
        return true;
    }

    /// <summary>
    /// This method figures out whether a given entity is currently entering a player's PVS range.
    /// This method will also check that the player's PVS entry budget is not being exceeded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private (bool Entering, bool BudgetExceeded) IsEnteringPvsRange(
        ref PvsData data,
        GameTick fromTick,
        GameTick previousStateTick,
        ref PvsBudget budget)
    {
        var enteredSinceLastSent = fromTick == GameTick.Zero
                                   || data.LastSeen == GameTick.Zero
                                   || data.LastSeen != previousStateTick;

        var entering = enteredSinceLastSent
                      || data.EntityLastAcked == GameTick.Zero
                      || data.EntityLastAcked < fromTick // this entity was not in the last acked state.
                      || data.LastLeftView >= fromTick; // entity left and re-entered sometime after the last acked tick

        if (entering && budget.EntryBytesLimit > 0
            && (budget.EntryBytesExhausted || budget.EntryBytes >= budget.EntryBytesLimit))
        {
            budget.EntryBytesExhausted = true;
            return (entering, true);
        }

        // If the entity is entering, but we already sent this entering entity in the last message, we won't add it to
        // the budget. Chances are the packet will arrive in a nice and orderly fashion, and the client will stick to
        // their requested budget. However this can cause issues if a packet gets dropped, because a player may create
        // 2x or more times the normal entity creation budget.
        if (enteredSinceLastSent)
        {
            // Entities that entered in earlier states and aren't acked yet get resent regardless. Only hold back new
            // ones while too many are still unacked, which keeps state sizes bounded during a burst on high ping.
            // This is typically how games do it but also we're a lot laggier / heavier than a normal game (for nowTM).
            if (budget.NewCount >= budget.NewLimit
                || budget.EnterCount >= budget.EnterLimit
                || budget.UnackedEnterCarried + budget.EnterCount >= budget.UnackedEnterLimit)
            {
                return (entering, true);
            }

            budget.EnterCount++;

            if (data.EntityLastAcked == GameTick.Zero)
                budget.NewCount++;
        }

        if (entering)
            budget.EnteringSent++;

        return (entering, false);
    }
}
