using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Robust.Shared.Collections;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

// This partial class contains code for turning a list of visible entities into actual entity states.
internal sealed partial class PvsSystem
{
    private bool _batchActive;
    private bool _frameSnapshots;
    private readonly BatchComponent?[] _batchComponents = new BatchComponent?[16384];

    private sealed record BatchComponent(IComponent Component, GameTick Modified, IComponentState State);

    // Проверки видимости и прав остаются в цикле получателя. В таблице нет
    // решений по ACK, входу в PVS и составу отправляемых компонентов.
    private IComponentState? BatchState(EntityUid uid, IComponent comp, ushort netId,
        ref ComponentGetState ev, out bool reusable, PvsSession? diagnostics)
    {
        if (diagnostics != null)
            diagnostics.Timing.CommonLookups++;
        var hash = unchecked(uid.GetHashCode() * 397 ^ netId);
        ref var slot = ref _batchComponents[hash & (_batchComponents.Length - 1)];
        var entry = Volatile.Read(ref slot);
        if (entry != null && ReferenceEquals(entry.Component, comp) && entry.Modified == comp.LastModifiedTick)
        {
            if (diagnostics != null)
                diagnostics.Timing.CommonHits++;
            reusable = true;
            ev.ExcludeReplays = false;
            return ev.State = entry.State;
        }

        if (diagnostics != null)
            diagnostics.Timing.CommonBuilds++;
        var current = BuildComponentState(uid, comp, netId, ref ev, out var exclude, diagnostics);
        reusable = false;
        if (current is null or IComponentDeltaState || exclude || entry != null)
            return current;

        var created = new BatchComponent(comp, comp.LastModifiedTick, current);
        entry = Interlocked.CompareExchange(ref slot, created, null);
        reusable = entry == null;
        return current;
    }

    /// <summary>
    /// Generates a network entity state for the given entity.
    /// </summary>
    /// <param name="player">The player to generate this state for. This may be null if the state is for replay recordings.</param>
    /// <param name="entityUid">Uid of the entity to generate the state from.</param>
    /// <param name="fromTick">Only provide delta changes from this tick.</param>
    /// <param name="meta">The entity's metadata component</param>
    /// <returns>New entity State for the given entity.</returns>
    private EntityState GetEntityState(ICommonSession? player, EntityUid entityUid, GameTick fromTick, MetaDataComponent meta, PvsSession? diagnostics = null)
        => GetEntityStateCore(player, entityUid, fromTick, meta, diagnostics, false)!;

    // Only use this when the caller already discards empty updates. Entry/full
    // states must retain their original entity identity and component-list rules.
    private EntityState? GetChangedEntityState(ICommonSession? player, EntityUid entityUid, GameTick fromTick,
        MetaDataComponent meta, PvsSession? diagnostics = null)
        => GetEntityStateCore(player, entityUid, fromTick, meta, diagnostics, true);

    private EntityState? GetEntityStateCore(ICommonSession? player, EntityUid entityUid, GameTick fromTick,
        MetaDataComponent meta, PvsSession? diagnostics, bool omitEmpty, bool reentry = false)
    {
        bool sendCompList = meta.LastComponentRemoved > fromTick;
        // On re-entry 299.1.1 only replays structural, predicted-dirty and explicitly
        // sent components. An open barrier can have a collidable local body even
        // though its cached server state still says otherwise. Resend its physics
        // to this viewer only, without dirtying the object for every other viewer.
        var restorePhysics = reentry && TryComp<PhysicsComponent>(entityUid, out var body)
            && body is { BodyType: BodyType.Static, Hard: true, CanCollide: false };
        var candidates = StateComponents(entityUid, meta, fromTick, sendCompList || restorePhysics);
        if (omitEmpty && !sendCompList && candidates.Count == 0)
            return null;
        // A dirty candidate can still be unchanged for this ACK or invisible to
        // this recipient. Only rent a change list once there is something to send.
        List<ComponentChange>? changed = null;
        HashSet<ushort>? netComps = sendCompList ? GetNetComponentSet() : null;
        var stateEv = new ComponentGetState(player, fromTick);
        // Keep the disabled/empty cache off the component hot path. The experimental
        // cache must not add another non-inlined call for every component by default.
        var commonStates = player == null ? null : CommonStatesForEntity(entityUid);
        var batch = _batchActive && player != null && omitEmpty && !sendCompList;
        var shareEntity = batch;
        var frame = _frameSnapshots && player != null && omitEmpty && !sendCompList &&
                    fromTick >= _candidateFromTick && meta.LastModifiedTick <= fromTick;
        if (frame && _movementPayloads.ForBaseline(meta, fromTick) is { } ready)
            return ready;

        try
        {
            foreach (var (netId, component) in candidates)
            {
                DebugTools.Assert(component.NetSyncEnabled);

                // Нельзя сохранить урезанную запись первого зрителя для владельца
                // или выдать остальным то, что видно только владельцу.
                if (frame && component.LastModifiedTick > fromTick &&
                    (component.SendOnlyToOwner || component.SessionSpecific || !component.NetSyncEnabled))
                    frame = false;

                if (component.Deleted || !component.Initialized)
                {
                    frame = false;
                    Log.Error($"Entity manager returned deleted or uninitialized component of type {component.GetType()} on entity {ToPrettyString(entityUid)} while generating entity state data for {player?.Name ?? "replay"}");
                    continue;
                }

                if (component.SendOnlyToOwner && player != null && player.AttachedEntity != entityUid)
                    continue;

                var restoreBody = restorePhysics && component is PhysicsComponent;
                if (!restoreBody && component.LastModifiedTick <= fromTick)
                {
                    if (sendCompList && (!component.SessionSpecific || player == null || EntityManager.CanGetComponentState(component, player)))
                        netComps!.Add(netId);
                    continue;
                }

                if (component.SessionSpecific && player != null && !EntityManager.CanGetComponentState(component, player))
                    continue;

                var excludeReplays = false;
                IComponentState? state = null;
                if (batch && _pvsOverride.BatchStates[netId] && !component.SendOnlyToOwner &&
                    !component.SessionSpecific && component.NetSyncEnabled && component is not IComponentDelta)
                {
                    state = BatchState(entityUid, component, netId, ref stateEv, out var reusable, diagnostics);
                    shareEntity &= reusable;
                    frame &= reusable;
                }
                else if (!restoreBody)
                {
                    shareEntity = false;
                    state = commonStates != null
                        ? CommonComponentState(commonStates, entityUid, component, netId, ref stateEv, out excludeReplays, diagnostics)
                        : BuildComponentState(entityUid, component, netId, ref stateEv, out excludeReplays, diagnostics);
                    frame &= !excludeReplays && component.CreationTick < fromTick &&
                        (component is TransformComponent && state is TransformComponentDeltaState { ChangedFields: PositionOnly } ||
                         component is PhysicsComponent && state is PhysicsComponentDeltaState { ChangedFields: VelocityOnly });
                }

                if (restoreBody || state is IComponentDeltaState && fromTick <= component.CreationTick)
                {
                    var fullStateEv = new ComponentGetState(player, GameTick.Zero);
                    state = commonStates != null
                        ? CommonComponentState(commonStates, entityUid, component, netId, ref fullStateEv, out excludeReplays, diagnostics)
                        : BuildComponentState(entityUid, component, netId, ref fullStateEv, out excludeReplays, diagnostics);
                }

                if (excludeReplays && player == null)
                    continue;

                (changed ??= GetComponentChangeList(candidates.Count)).Add(new ComponentChange(netId, state, component.LastModifiedTick));

    #if DEBUG
                if (state is IComponentDeltaState && fromTick <= component.CreationTick)
                {
                    DebugTools.Assert(false,
                        $"Expected full state for {ToPrettyString(entityUid)} / {EntityManager.ComponentFactory.CompName(component.GetType())}; got {state.GetType().Name}. From={fromTick}, event from={stateEv.FromTick}, creation={component.CreationTick}, modified={component.LastModifiedTick}.");
                }
    #endif

                if (sendCompList)
                    netComps!.Add(netId);
            }

            DebugTools.Assert(meta.EntityLastModifiedTick >= meta.LastComponentRemoved);
            DebugTools.Assert(GetEntity(meta.NetEntity) == entityUid);
            if (omitEmpty && changed == null && netComps == null)
                return null;
            // BudgetGrid дописывает страницы тайлов в список конкретного игрока.
            if (frame && changed is { Count: > 0 } && !HasComp<MapGridComponent>(entityUid) &&
                _movementPayloads.Publish(meta, fromTick, changed) is { } published)
            {
                _componentChangeListPool.Return(changed);
                return published;
            }

            if (shareEntity && changed is { Count: > 0 } && !HasComp<MapGridComponent>(entityUid) &&
                _movementPayloads.Share(meta.NetEntity, meta.EntityLastModifiedTick, changed) is { } shared)
            {
                _componentChangeListPool.Return(changed);
                return shared;
            }
            changed ??= GetComponentChangeList(0);
            var entState = new EntityState(meta.NetEntity, changed, meta.EntityLastModifiedTick, netComps);

            return entState;
        }
        catch
        {
            // A failing content GetState handler must release states already built
            // for this entity; ownership transfers only when EntityState is returned.
            if (changed != null)
                _componentChangeListPool.Return(changed);
            if (netComps != null) _netComponentSetPool.Return(netComps);
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IComponentState? BuildComponentState(EntityUid uid, IComponent comp, ushort netId,
        ref ComponentGetState stateEv, out bool excludeReplays, PvsSession? diagnostics = null)
    {
        if (diagnostics?.Timing.Detailed == true)
            return BuildMeasuredComponentState(uid, comp, netId, ref stateEv, out excludeReplays, diagnostics);
#if DEBUG
        if (!comp.NetSyncEnabled)
            DebugTools.Assert(false, $"Attempting to get component state for an un-synced component: {comp.GetType()}");
#endif
        // The ordinary path needs no sampling, dictionary aggregation or exception
        // accounting. Let it inline into the recipient loop. Handler exceptions still
        // reach the existing per-session serialization error boundary unchanged.
        stateEv.State = null;
        stateEv.ExcludeReplays = false;
        _getStateHandlers![netId]?.Invoke(uid, comp, ref Unsafe.As<ComponentGetState, EntityEventBus.Unit>(ref stateEv));
        excludeReplays = stateEv.ExcludeReplays;
        return stateEv.State;
    }

    private IComponentState? BuildMeasuredComponentState(EntityUid uid, IComponent comp, ushort netId,
        ref ComponentGetState stateEv, out bool excludeReplays, PvsSession diagnostics)
    {
#if DEBUG
        if (!comp.NetSyncEnabled)
            DebugTools.Assert(false, $"Attempting to get component state for an un-synced component: {comp.GetType()}");
#endif
        // Reset the ComponentGetState data.
        stateEv.State = null;
        stateEv.ExcludeReplays = false;

        var record = diagnostics?.Timing.Detailed == true;
        var sample = record && diagnostics!.Timing.SampleComponents &&
            (++diagnostics.Timing.ComponentCandidates & 7) == (diagnostics.Timing.Tick.Value & 7) &&
            diagnostics.Timing.ComponentSamples < 64;
        if (record)
        {
            ref var timing = ref diagnostics!.Timing;
            timing.ComponentCalls++;
            if (comp is IComponentDelta delta && delta.LastUnclassifiedDirty > stateEv.FromTick) timing.UnclassifiedStates++;
            if (comp is TransformComponent) timing.TransformStates++;
            if (comp is Robust.Shared.Physics.Components.PhysicsComponent) timing.PhysicsStates++;
        }
        var started = sample ? Stopwatch.GetTimestamp() : 0;
        try
        {
            _getStateHandlers![netId]?.Invoke(uid, comp, ref Unsafe.As<ComponentGetState, EntityEventBus.Unit>(ref stateEv));
        }
        catch
        {
            if (record) diagnostics!.Timing.ComponentFailures++;
            throw;
        }
        finally
        {
            if (sample)
            {
                var elapsed = Stopwatch.GetTimestamp() - started;
                ref var measured = ref diagnostics!.Timing;
                measured.ComponentSamples++;
                var components = measured.Components!;
                var stats = components.GetValueOrDefault(netId);
                stats.Elapsed += elapsed;
                stats.Samples++;
                if (elapsed > stats.Maximum) { stats.Maximum = elapsed; stats.WorstEntity = uid; }
                components[netId] = stats;
            }
        }

        var state = stateEv.State;
        excludeReplays = stateEv.ExcludeReplays;
        if (record)
        {
            ref var timing = ref diagnostics!.Timing;
            if (state == null) timing.NullStates++;
            if (state is IComponentDeltaState) timing.DeltaStates++;
        }
        return state;
    }

    /// <summary>
    /// Variant of <see cref="GetEntityState"/> that includes all entity data, including data that can be inferred implicitly from the entity prototype.
    /// </summary>
    private EntityState GetFullEntityState(ICommonSession player, EntityUid entityUid, MetaDataComponent meta, PvsSession? diagnostics = null)
    {
        var bus = EntityManager.EventBusInternal;
        var changed = GetComponentChangeList(meta.NetComponents.Count);
        var stateEv = new ComponentGetState(player, GameTick.Zero);
        var commonStates = CommonStatesForEntity(entityUid);

        HashSet<ushort> netComps = GetNetComponentSet();

        try
        {
            foreach (var (netId, component) in meta.NetComponents)
            {
                DebugTools.Assert(component.NetSyncEnabled);

                if (component.SendOnlyToOwner && player.AttachedEntity != entityUid)
                    continue;

                if (component.SessionSpecific && !EntityManager.CanGetComponentState(bus, component, player))
                    continue;

                var state = commonStates != null
                    ? CommonComponentState(commonStates, entityUid, component, netId, ref stateEv, out _, diagnostics)
                    : BuildComponentState(entityUid, component, netId, ref stateEv, out _, diagnostics);
                DebugTools.Assert(state is not IComponentDeltaState);
                changed.Add(new ComponentChange(netId, state, component.LastModifiedTick));
                netComps.Add(netId);
            }

            var entState = new EntityState(meta.NetEntity, changed, meta.EntityLastModifiedTick, netComps);

            return entState;
        }
        catch
        {
            // A failing content GetState handler must release states already built
            // for this entity; ownership transfers only when EntityState is returned.
            _componentChangeListPool.Return(changed);
            if (netComps != null) _netComponentSetPool.Return(netComps);
            throw;
        }
    }

    /// <summary>
    /// Gets all entity states that have been modified after and including the provided tick.
    /// </summary>
    private void GetAllEntityStates(PvsSession pvsSession)
    {
        var session = pvsSession.Session;
        var toTick = _gameTiming.CurTick;
        var fromTick = pvsSession.FromTick;

        var toSend = _uidSetPool.Get();
        var chunkStates = new ValueList<EntityState>();
        DebugTools.Assert(toSend.Count == 0);
        bool enumerateAll = false;
        DebugTools.AssertEqual(toTick, _gameTiming.CurTick);
        DebugTools.Assert(toTick > fromTick);

        // Null sessions imply this is a replay.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session == null)
        {
            enumerateAll = fromTick == GameTick.Zero;
        }
        else if (fromTick == GameTick.Zero || !_seenAllEnts.Contains(session))
        {
            enumerateAll = true;
            fromTick = GameTick.Zero;
        }

        if (toTick.Value - fromTick.Value > DirtyBufferSize)
        {
            // Fall back to enumerating over all entities.
            enumerateAll = true;
        }

        if (enumerateAll)
        {
            var query = AllEntityQuery<MetaDataComponent>();
            while (query.MoveNext(out var uid, out var md))
            {
                if (md.EntityLifeStage < EntityLifeStage.Initialized || md.EntityLifeStage >= EntityLifeStage.Terminating)
                    continue;
                DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                if (md.EntityLastModifiedTick <= fromTick)
                    continue;

                // An ACK older than the dirty ring requires a full scan, but known entities
                // still use deltas. All changes may be private to another recipient.
                if (fromTick != GameTick.Zero && !pvsSession.RequestedFull && md.PvsData != PvsIndex.Invalid &&
                    _metadataMemory.GetRef(md.PvsData.Index).MatchesSnapshot(fromTick))
                {
                    var delta = GetChangedEntityState(session, uid, fromTick, md, _detailPvs ? pvsSession : null);
                    if (delta != null)
                        AddOrderedState(pvsSession, delta, md, ref chunkStates);
                    continue;
                }

                // First publication must include components populated before initialization,
                // even if the client acknowledged other entities after this one was allocated.
                var state = pvsSession.RequestedFull && session != null
                    ? GetFullEntityState(session, uid, md, _detailPvs ? pvsSession : null)
                    : GetEntityState(session, uid, GameTick.Zero, md, _detailPvs ? pvsSession : null);

                if (state.Empty)
                {
                    Log.Error($@"{nameof(GetEntityState)} returned an empty state while enumerating entities.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                }

                AddOrderedState(pvsSession, state, md, ref chunkStates);
            }
        }
        else
        {
            for (var i = fromTick.Value + 1; i <= toTick.Value; i++)
            {
                if (!TryGetDirtyEntities(new GameTick(i), out var add, out var dirty))
                {
                    // This should be unreachable if `enumerateAll` is false.
                    throw new Exception($"Failed to get tick dirty data. tick: {i}, from: {fromTick}, to {toTick}, buffer: {DirtyBufferSize}");
                }

                foreach (var uid in add)
                {
                    if (!toSend.Add(uid) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    if (md.EntityLifeStage < EntityLifeStage.Initialized || md.EntityLifeStage >= EntityLifeStage.Terminating)
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    // A deferred allocation may predate the client's ACK without ever
                    // having been sent. Include components loaded before that ACK too.
                    var state = GetEntityState(session, uid, md.CreationTick <= fromTick ? GameTick.Zero : fromTick,
                        md, _detailPvs ? pvsSession : null);

                    if (state.Empty)
                    {
                        Log.Error($@"{nameof(GetEntityState)} returned an empty state for a new entity.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                        ReturnEntityState(state);
                        continue;
                    }

                    AddOrderedState(pvsSession, state, md, ref chunkStates);
                }

                foreach (var uid in dirty)
                {
                    DebugTools.Assert(!add.Contains(uid));
                    if (!toSend.Add(uid) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    if (md.EntityLifeStage < EntityLifeStage.Initialized || md.EntityLifeStage >= EntityLifeStage.Terminating)
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    var state = GetChangedEntityState(session, uid, fromTick, md, _detailPvs ? pvsSession : null);
                    if (state != null)
                        AddOrderedState(pvsSession, state, md, ref chunkStates);
                }
            }
        }

        pvsSession.States.AddRange(chunkStates);
        _uidSetPool.Return(toSend);
    }

    private static void AddOrderedState(
        PvsSession pvsSession,
        EntityState state,
        MetaDataComponent meta,
        ref ValueList<EntityState> chunkStates)
    {
        if ((meta.Flags & MetaDataFlags.ChunkEntity) != 0)
        {
            chunkStates.Add(state);
            return;
        }

        // Chunk entities are nullspace entities, so their root relationship is not captured by the client's
        // transform-parent state sort. Keep all-game-state emission consistent with PVS chunk emission: roots first,
        // attached chunk entities second.
        pvsSession.States.Add(state);
    }
}
