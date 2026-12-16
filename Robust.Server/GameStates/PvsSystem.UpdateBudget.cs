using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

/// <summary>Server scheduling only; no client or wire-format changes.</summary>
[CVarDefs]
public static class PvsUpdateCVars
{
    public static readonly CVarDef<int> GridBytes = CVarDef.Create("net.pvs_grid_bytes", 12 * 1024 * 1024, CVar.SERVERONLY);
    public static readonly CVarDef<int> Limit = CVarDef.Create("net.pvs_update_budget", 0, CVar.SERVERONLY);
    public static readonly CVarDef<int> MaximumDelay = CVarDef.Create("net.pvs_update_max_delay", 4, CVar.SERVERONLY);
}

internal sealed partial class PvsSystem
{
    private const int PendingUpdateLimit = 8192;
    private int _updateLimit, _maximumUpdateDelay = 4;

    private void InitializeUpdateBudget()
    {
        Subs.CVar(_configManager, PvsUpdateCVars.GridBytes, value => _gridBytes = Math.Clamp(value, 4096, 24 * 1024 * 1024), true);
        Subs.CVar(_configManager, PvsUpdateCVars.Limit, value => _updateLimit = Math.Clamp(value, 0, 65536), true);
        Subs.CVar(_configManager, PvsUpdateCVars.MaximumDelay, value => _maximumUpdateDelay = Math.Clamp(value, 1, 8), true);
    }

    private bool PriorityUpdate(PvsSession session, EntityUid uid)
    {
        var transform = FrameTransform(uid);
        // Parents and spatial roots cannot lag their dependants. Also protect every
        // viewer, the controlled entity and its children (hands, equipment, etc.).
        if (transform.ChildCount != 0 || HasComp<MapGridComponent>(uid) || HasComp<MapComponent>(uid)
            || session.Session.AttachedEntity is { } actor && (uid == actor || transform.ParentUid == actor)) return true;
        foreach (var viewer in session.Viewers)
            if (viewer.Owner == uid || transform.ParentUid == viewer.Owner) return true;
        var position = _transform.GetWorldPosition(transform);
        foreach (var viewer in session.ViewerData)
            if (transform.MapUid == viewer.Map && Vector2.DistanceSquared(position, viewer.Coordinates.Position) <= 64)
                return true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool DeferKnownUpdate(PvsSession session, EntityUid uid, PvsIndex index,
        ref PvsData data, GameTick modified, out GameTick baseline)
    {
        baseline = session.FromTick;
        if (_updateLimit == 0 && session.PendingUpdates.Count == 0) return false;
        var now = _gameTiming.CurTick;
        var pending = session.PendingUpdates.TryGetValue(index, out var held);
        baseline = pending ? held.Baseline : session.FromTick;
        // Flush once due/disabled. After resuming, include the update in EVERY state
        // until its real ACK; otherwise ACKing a later withheld packet loses data.
        if (pending && held.Sent != GameTick.Zero) return false;
        if (_updateLimit == 0 || session.SuppressUpdateBudget || session.RequestedFull || modified <= baseline
            || data.LastSeen != session.LastSerializedTick || data.EntityLastAcked == GameTick.Zero
            || data.LastLeftView >= baseline || !pending && data.EntityLastAcked != session.FromTick)
            return false;
        if (pending && now.Value - held.Since.Value >= _maximumUpdateDelay) return false;
        if (session.Budget.DirtyCount < _updateLimit || PriorityUpdate(session, uid)) return false;
        if (!pending)
        {
            if (session.PendingUpdates.Count >= PendingUpdateLimit) return false;
            // Spread deadlines across entities rather than forcing every deferred
            // object on the same fourth tick after a mass visibility update.
            var phase = Math.Min(now.Value, (uint)(index.Index % _maximumUpdateDelay));
            session.PendingUpdates.Add(index, new PendingPvsUpdate(baseline, now - phase, GameTick.Zero));
        }
        // Visibility continues. The ACK path deliberately does NOT advance this
        // entity's state baseline while it only acknowledges its visibility.
        session.PreviousVisibleCount++;
        data.LastSeen = now;
        session.ToSend!.Add(index);
        session.DeferredUpdates++;
        return true;
    }

    internal static void AcknowledgeEntityUpdate(PvsSession session, PvsIndex index,
        ref PvsData data, GameTick ackedTick)
    {
        if (session.PendingUpdates.TryGetValue(index, out var pending))
        {
            if (pending.Sent == GameTick.Zero || ackedTick < pending.Sent) return;
            session.PendingUpdates.Remove(index);
        }
        data.EntityLastAcked = ackedTick;
    }
}

internal readonly record struct PendingPvsUpdate(GameTick Baseline, GameTick Since, GameTick Sent);
