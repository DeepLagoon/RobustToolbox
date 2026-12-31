using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code for handling sending PVS overrides, i.e., entities that ignore normal PVS
// range/chunk restrictions.
internal sealed partial class PvsSystem
{
    private readonly List<PvsChunk.ChunkEntity> _cachedForceOverride = new();
    private readonly List<PvsChunk.ChunkEntity> _cachedGlobalOverride = new();

    private readonly HashSet<EntityUid> _forceOverrideSet = new();
    private readonly HashSet<EntityUid> _globalOverrideSet = new();
    private int _reportedInvalidOverrideSources;

    private enum OverrideSource
    {
        SessionOverrides,
        Viewers,
        SessionForceSend,
        ExpandEventEntities,
        ExpandEventRecursiveEntities,
    }

    private void AddAllOverrides(PvsSession session)
    {
        var fromTick = session.FromTick;
        var mask = RaiseExpandEvent(session, fromTick);

        foreach (ref var ent in CollectionsMarshal.AsSpan(_cachedGlobalOverride))
        {
            ref var meta = ref _metadataMemory.GetRef(ent.Ptr.Index);
            meta.Validate(ent.Meta);

            // PVS overrides still respect visibility masks
            if ((mask & meta.VisMask) == meta.VisMask)
                AddEntity(session, ref ent, ref meta, fromTick);
        }

        if (!_pvsOverride.SessionOverrides.TryGetValue(session.Session, out var sessionOverrides))
            return;

        foreach (var uid in sessionOverrides)
        {
            AddOverride(session, uid, fromTick, addChildren: true, mask, OverrideSource.SessionOverrides);
        }
    }

    /// <summary>
    /// Adds all entities that ignore normal pvs budgets.
    /// </summary>
    private void AddForcedEntities(PvsSession session)
    {
        // Forced overrides do not respect visibility masks, so we set all bits.
        var mask = -1;

        // Ignore PVS budgets
        session.Budget = new()
        {
            NewLimit = int.MaxValue,
            EnterLimit = int.MaxValue,
            UnackedEnterLimit = int.MaxValue,
            UnackedEnterCarried = session.LastEnteringSent,
        };

        var fromTick = session.FromTick;
        // Global overrides contain every map and grid in the world. Reserve the first
        // page for the viewer hierarchy and spatial roots in nearest-first order.
        foreach (var uid in session.Viewers)
            AddOverride(session, uid, fromTick, addChildren: false, mask, OverrideSource.Viewers);

        // A static, partially sent grid has no native dirty state. Give it a
        // turn before distant creations can consume the whole page again.
        if (fromTick != GameTick.Zero && session.Grids.Streams.Count != 0)
        {
            foreach (var (uid, stream) in session.Grids.Streams)
            {
                if (stream.SentAt == _gameTiming.CurTick || !_forceOverrideSet.Contains(uid))
                    continue;
                if (RecursivelyAddOverride(session, uid, fromTick, false, mask)
                    && stream.SentAt != _gameTiming.CurTick
                    && session.Grids.Streams.TryGetValue(uid, out var current) && current == stream)
                    ContinueGrid(session, uid, stream);
                break;
            }
        }

        if (fromTick == GameTick.Zero || session.Grids.PrioritizeLocal)
        {
            foreach (var (chunk, _) in CollectionsMarshal.AsSpan(session.Chunks))
            {
                if (AddEntity(session, chunk.Map, fromTick) && chunk.Map.Owner != chunk.Root.Owner)
                    AddEntity(session, chunk.Root, fromTick);
            }
        }

        if (_pvsOverride.SessionForceSend.TryGetValue(session.Session, out var sessionForce))
        {
            foreach (var uid in sessionForce)
                AddOverride(session, uid, fromTick, addChildren: false, mask, OverrideSource.SessionForceSend);
        }

        // Preserve the per-recipient ACK and the original forced-root order.
        // Match the chunk path for unchanged roots already acknowledged by this viewer.
        var metadata = _metadataMemory.GetSpan();
        var currTick = _gameTiming.CurTick;
        var last = session.LastSerializedTick;
        var full = session.RequestedFull;
        var history = session.ToSend!;
        foreach (ref var ent in CollectionsMarshal.AsSpan(_cachedForceOverride))
        {
            ref var meta = ref metadata[ent.Ptr.Index];
            meta.Validate(ent.Meta);
            ref var data = ref session.DataMemory.GetRef(ent.Ptr.Index);
            if (data.LastSeen == currTick) continue;
            if (meta.LifeStage >= EntityLifeStage.Initialized && meta.LifeStage < EntityLifeStage.Terminating &&
                ent.Meta.EntityLifeStage >= EntityLifeStage.Initialized &&
                CanReuseEntityVisibility(ref data, meta.LastModifiedTick, fromTick, last, full))
            {
                data.LastSeen = currTick;
                session.PreviousVisibleCount++;
                history.Add(ent.Ptr);
                continue;
            }
            AddEntity(session, ref ent, ref meta, ref data, fromTick);
        }

        // Forced roots must not consume the normal creation allowance for local entities.
        session.Budget.NewCount = session.Budget.EnterCount = 0;
    }

    private int RaiseExpandEvent(PvsSession session, GameTick fromTick)
    {
        var expandEvent = new ExpandPvsEvent(session.Session, session.VisMask);

        if (session.Session.AttachedEntity != null)
            RaiseLocalEvent(session.Session.AttachedEntity.Value, ref expandEvent, true);
        else
            RaiseLocalEvent(ref expandEvent);

        if (expandEvent.Entities != null)
        {
            foreach (var uid in expandEvent.Entities)
            {
                AddOverride(session, uid, fromTick, addChildren: false, expandEvent.VisMask, OverrideSource.ExpandEventEntities);
            }
        }

        if (expandEvent.RecursiveEntities == null)
            return expandEvent.VisMask;

        foreach (var uid in expandEvent.RecursiveEntities)
        {
            AddOverride(session, uid, fromTick, addChildren: true, expandEvent.VisMask, OverrideSource.ExpandEventRecursiveEntities);
        }

        return expandEvent.VisMask;
    }

    private void AddOverride(PvsSession session, EntityUid uid, GameTick fromTick, bool addChildren, int mask, OverrideSource source)
    {
        if (uid.IsValid())
        {
            RecursivelyAddOverride(session, uid, fromTick, addChildren, mask);
            return;
        }

        var flag = 1 << (int) source;
        if ((Interlocked.Or(ref _reportedInvalidOverrideSources, flag) & flag) == 0)
            Log.Warning($"Ignored invalid entity {uid} received from {source}.");
    }

    /// <summary>
    /// Recursively add an entity and all of its parents to the to-send set. This optionally also adds all children.
    /// </summary>
    private bool RecursivelyAddOverride(PvsSession session, EntityUid uid, GameTick fromTick, bool addChildren, int mask)
    {
        if (!_xformQuery.TryGetComponent(uid, out var xform))
        {
            // Can happen if systems add deleted entities to PVS move event.
            Log.Error($"Attempted to add non-existent entity {uid} to PVS override for session {session.Session}");
            return false;
        }

        var parent = xform.ParentUid;

        // First we process all parents. This is because while this entity may already have been added
        // to the toSend set, it doesn't guarantee that its parents have been. E.g., if a player ghost just teleported
        // to follow a far away entity, the player's own entity is still being sent, but we need to ensure that we also
        // send the new parents, which may otherwise be delayed because of the PVS budget.
        if (parent.IsValid() && !RecursivelyAddOverride(session, parent, fromTick, false, mask))
            return false;

        if (!_metaQuery.TryGetComponent(uid, out var meta))
            return false;

        if ((mask & meta.VisibilityMask) != meta.VisibilityMask)
            return false;

        if (!AddEntity(session, (uid, meta), fromTick))
            return false;

        if (addChildren)
            RecursivelyAddChildren(session, xform, fromTick, mask);

        return true;
    }

    /// <summary>
    /// Recursively add an entity and all of its children to the to-send set.
    /// </summary>
    private void RecursivelyAddChildren(PvsSession session, TransformComponent xform, GameTick fromTick, int mask)
    {
        foreach (var child in xform._children)
        {
            if (!_xformQuery.TryGetComponent(child, out var childXform))
            {
                Log.Error($"Encountered deleted child {child} while recursively adding children.");
                continue;
            }

            var metadata = _metaQuery.GetComponent(child);

            if ((mask & metadata.VisibilityMask) != metadata.VisibilityMask)
                continue;

            if (!AddEntity(session, (child, metadata), fromTick))
                return; // Budget was exceeded (or some error occurred) -> return instead of continue.

            RecursivelyAddChildren(session, childXform, fromTick, mask);
        }
    }

    private void CacheGlobalOverrides()
    {
        _cachedForceOverride.Clear();
        _forceOverrideSet.Clear();
        foreach (var uid in _pvsOverride.ForceSend)
        {
            CacheOverrideParents(uid, _cachedForceOverride, _forceOverrideSet, out _);
        }

        _cachedGlobalOverride.Clear();
        _globalOverrideSet.Clear();
        foreach (var uid in _pvsOverride.GlobalOverride)
        {
            CacheOverrideParents(uid, _cachedGlobalOverride, _globalOverrideSet, out var xform);
            CacheOverrideChildren(xform, _cachedGlobalOverride, _globalOverrideSet);
        }
    }

    private bool CacheOverrideParents(
        EntityUid uid,
        List<PvsChunk.ChunkEntity> list,
        HashSet<EntityUid> set,
        out TransformComponent xform)
    {
        xform = _xformQuery.GetComponent(uid);

        // This cache is assembled on the game thread, without callbacks or
        // hierarchy changes. An entry already cached here has all its parents.
        // Unlike the per-session to-send set, it is safe to stop this walk early.
        if (set.Contains(uid))
            return true;

        if (xform.ParentUid != EntityUid.Invalid && !CacheOverrideParents(xform.ParentUid, list, set, out _))
            return false;

        if (!set.Add(uid))
            return true;

        if (!_metaQuery.TryGetComponent(uid, out var meta))
        {
            Log.Error($"Encountered deleted entity in global overrides: {uid}");
            set.Remove(uid);
            return false;
        }

        list.Add(new(uid, meta));
        return true;
    }

    private void CacheOverrideChildren(TransformComponent xform, List<PvsChunk.ChunkEntity> list, HashSet<EntityUid> set)
    {
        foreach (var child in xform._children)
        {
            if (!_xformQuery.TryGetComponent(child, out var childXform))
            {
                Log.Error($"Encountered deleted child {child} while recursively adding children.");
                continue;
            }

            if (set.Add(child))
                list.Add(new(child, _metaQuery.GetComponent(child)));

            CacheOverrideChildren(childXform, list, set);
        }
    }
}
