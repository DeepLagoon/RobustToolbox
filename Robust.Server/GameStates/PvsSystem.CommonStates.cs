using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

[CVarDefs]
internal static class PvsCommonStateCVars
{
    // Experimental until the recipient/ACK regressions and Release comparison are run.
    public static readonly CVarDef<bool> Enabled = CVarDef.Create("net.pvs_common_states", false, CVar.SERVERONLY);
}

internal sealed partial class PvsSystem
{
    private const int CommonStateLimit = 8192;
    private readonly Dictionary<(EntityUid Entity, ushort Component, GameTick From), CommonStateSlot> _commonStates = new();
    private readonly Dictionary<GameTick, int> _commonStateViewers = new();
    private readonly List<GameTick> _commonStateBaselines = new();
    private readonly List<CommonStateSlot> _commonStateSlots = new();
    private int _commonSlotsUsed;
    private GameTick _commonStateTick;
    private long _commonPreparationTicks;

    private sealed class CommonStateSlot
    {
        public IComponent? Component;
        public GameTick Modified;
        public GameTick Created;
        private GameTick _from;
        private ulong _aspects;
        public IComponentState? State;
        public bool ExcludeReplays;
        public int Ready;
        private (Vector2, Angle, EntityUid, bool, bool) _transform;
        private (bool, bool, bool, BodyStatus, Vector2, float, BodyType, float, float, float, Vector2, float) _physics;

        public void Capture(IComponent component, GameTick from)
        {
            Component = component;
            Modified = component.LastModifiedTick;
            Created = component.CreationTick;
            _from = from;
            _aspects = from > Created && component is IComponentDelta delta
                ? Robust.Shared.GameObjects.EntityManager.GetModifiedAspects(delta, from)
                : 0;
            if (component is TransformComponent x)
                _transform = (x.LocalPosition, x.LocalRotation, x.ParentUid, x.NoLocalRotation, x.Anchored);
            else if (component is PhysicsComponent p)
                _physics = (p.CanCollide, p.SleepingAllowed, p.FixedRotation, p.BodyStatus, p.LinearVelocity,
                    p.AngularVelocity, p.BodyType, p.Friction, p.LinearDamping, p.AngularDamping, p.Force, p.Torque);
        }

        public bool Matches(IComponent component) => ReferenceEquals(Component, component)
            && Modified == component.LastModifiedTick && Created == component.CreationTick
            && !component.Deleted && component.Initialized
            && !component.SendOnlyToOwner && !component.SessionSpecific
            // Dirty ticks have tick precision: a second mutation in the same tick must
            // invalidate the snapshot as well. Compare exact native inputs, not a hash.
            && (component is TransformComponent x
                ? _transform.Equals((x.LocalPosition, x.LocalRotation, x.ParentUid, x.NoLocalRotation, x.Anchored))
                : component is PhysicsComponent p && _physics.Equals((p.CanCollide, p.SleepingAllowed,
                    p.FixedRotation, p.BodyStatus, p.LinearVelocity, p.AngularVelocity, p.BodyType,
                    p.Friction, p.LinearDamping, p.AngularDamping, p.Force, p.Torque)))
            // DirtyField can widen a delta within this tick without changing a value.
            // Matching values alone would reuse a state that omits that forced field.
            && (_from <= Created || component is not IComponentDelta delta
                || _aspects == Robust.Shared.GameObjects.EntityManager.GetModifiedAspects(delta, _from));

        public void Clear()
        {
            Ready = 0;
            Component = null;
            State = null;
            ExcludeReplays = false;
        }
    }

    private void PrepareCommonComponentStates()
    {
        if (!_configManager.GetCVar(PvsCommonStateCVars.Enabled) || _candidateRanges.Count == 0)
            return;

        var started = _detailPvs ? Stopwatch.GetTimestamp() : 0;
        try
        {
            PrepareCommonComponentStatesCore();
        }
        finally
        {
            if (_detailPvs) _commonPreparationTicks = Stopwatch.GetTimestamp() - started;
        }
    }

    private void PrepareCommonComponentStatesCore()
    {
        // FromTick still describes the PREVIOUS serialization here. UpdateSession runs
        // on the recipient worker, after its queued ACK has been consumed. Use the same
        // current ACK input as UpdateSession, or a healthy recipient misses every frame.
        foreach (var session in _sessions)
        {
            CountCommonBaseline(session.RequestedFull ? GameTick.Zero : session.LastReceivedAck);
            // Consuming a valid queued ACK can finish a full resync on the worker.
            // It can also fail to find history and leave RequestedFull set. Preparing
            // both exact keys is safe; never predict that full synchronization succeeded.
            if (session.RequestedFull && session.QueuedAck && session.LastReceivedAck != GameTick.Zero)
                CountCommonBaseline(session.LastReceivedAck);
        }

        foreach (var (from, viewers) in _commonStateViewers)
            if (viewers >= CandidateMinimumViewers)
                _commonStateBaselines.Add(from);
        if (_commonStateBaselines.Count == 0)
            return;

        _commonStateTick = _gameTiming.CurTick;
        foreach (var (uid, range) in _candidateRanges)
        {
            for (var i = range.Start; i < range.Start + range.Count; i++)
            {
                var (netId, component) = _candidateComponents[i];
                // These two engine handlers are recipient-independent and construct read-only
                // snapshots. Do not extend this whitelist to content-defined states by default.
                var type = component.GetType();
                if (type != typeof(TransformComponent) && type != typeof(PhysicsComponent)
                    || component.SendOnlyToOwner || component.SessionSpecific
                    || component.Deleted || !component.Initialized)
                    continue;

                foreach (var from in _commonStateBaselines)
                {
                    if (component.LastModifiedTick <= from)
                        continue;
                    if (_commonSlotsUsed == CommonStateLimit)
                        return;
                    if (_commonSlotsUsed == _commonStateSlots.Count)
                        _commonStateSlots.Add(new CommonStateSlot());
                    var slot = _commonStateSlots[_commonSlotsUsed++];
                    slot.Capture(component, from);
                    _commonStates.Add((uid, netId, from), slot);
                }
            }
        }
    }

    private void CountCommonBaseline(GameTick from)
    {
        if (from != GameTick.Zero && from < _candidateFromTick)
            return;
        _commonStateViewers[from] = _commonStateViewers.GetValueOrDefault(from) + 1;
    }

    private void ClearCommonComponentStates()
    {
        // All state-construction workers have joined before this is called. Clearing a
        // slot releases references, without mutating states still owned by recipients.
        _commonStateTick = default;
        _commonStates.Clear();
        _commonStateViewers.Clear();
        _commonStateBaselines.Clear();
        _commonPreparationTicks = 0;
        for (var i = 0; i < _commonSlotsUsed; i++)
            _commonStateSlots[i].Clear();
        _commonSlotsUsed = 0;
    }

    private bool HasCommonComponentStates => _commonSlotsUsed != 0 && _commonStateTick == _gameTiming.CurTick;

    private IComponentState? CommonComponentState(EntityUid uid, IComponent comp, ushort netId,
        ref ComponentGetState stateEv, out bool excludeReplays, PvsSession? diagnostics = null)
    {
        // Replay, authorization and component-list filtering retain their original paths.
        if (stateEv.Player == null || comp is not (TransformComponent or PhysicsComponent))
            return BuildComponentState(uid, comp, netId, ref stateEv, out excludeReplays, diagnostics);

        var detailed = diagnostics?.Timing.Detailed == true;
        if (detailed) diagnostics!.Timing.CommonLookups++;
        if (!_commonStates.TryGetValue((uid, netId, stateEv.FromTick), out var slot))
        {
            if (detailed) diagnostics!.Timing.CommonMisses++;
            return BuildComponentState(uid, comp, netId, ref stateEv, out excludeReplays, diagnostics);
        }
        if (!slot.Matches(comp))
        {
            if (detailed) diagnostics!.Timing.CommonInvalidated++;
            return BuildComponentState(uid, comp, netId, ref stateEv, out excludeReplays, diagnostics);
        }
        if (detailed) diagnostics!.Timing.CommonHits++;

        if (Volatile.Read(ref slot.Ready) == 0)
        {
            lock (slot)
            {
                if (slot.Ready == 0)
                {
                    if (detailed) diagnostics!.Timing.CommonBuilds++;
                    // Invoke the original handler lazily, only when a recipient actually
                    // needs it. Preparation must not introduce extra GetState callbacks.
                    slot.State = BuildComponentState(uid, comp, netId, ref stateEv, out slot.ExcludeReplays, diagnostics);
                    Volatile.Write(ref slot.Ready, 1);
                }
                else if (detailed)
                    diagnostics!.Timing.CommonRacedHits++;
            }
        }
        stateEv.State = slot.State;
        excludeReplays = stateEv.ExcludeReplays = slot.ExcludeReplays;
        return slot.State;
    }
}
