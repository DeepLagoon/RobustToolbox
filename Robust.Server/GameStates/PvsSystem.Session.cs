using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
#if DEBUG
    // Empty worker-local scratch only; no references to entity states or sessions are retained.
    [ThreadStatic] private static HashSet<NetEntity>? _stateEntityAssertions;
#endif
    /// <summary>
    /// If PVS disabled then we'll track if we've dumped all entities on the player.
    /// This way any future ticks can be orders of magnitude faster as we only send what changes.
    /// </summary>
    private HashSet<ICommonSession> _seenAllEnts = new();

    internal readonly Dictionary<ICommonSession, PvsSession> PlayerData = new();
    private int _nextSessionDiagnosticId;
    // Rebuilt alongside _sessions on the game thread; workers never mutate this set.
    private readonly HashSet<PvsSession> _serializationSessions = new();

    private List<ICommonSession> _disconnected = new();

    private PvsSession GetOrNewPvsSession(ICommonSession session)
    {
        if (!PlayerData.TryGetValue(session, out var pvsSession))
        {
            WaitDeletionTask();
            var memoryRegion = CreateSessionDataMemory();
            PlayerData[session] = pvsSession = new(session, memoryRegion)
            {
                DiagnosticId = ++_nextSessionDiagnosticId,
            };
        }

        return pvsSession;
    }

    internal GameState ComputeSessionState(PvsSession session)
    {
        var detailed = session.Timing.Detailed;
        var start = detailed ? Stopwatch.GetTimestamp() : 0;
        UpdateSession(session);
        BeginGridTransfer(session);
        if (detailed)
        {
            var now = Stopwatch.GetTimestamp();
            session.Timing.PrepareSession = now - start;
            start = now;
        }

        if (CullingEnabled && !session.DisableCulling)
            GetEntityStates(session);
        else
        {
            GetAllEntityStates(session);
            BudgetUnculledGrids(session);
        }

        FinishGridTransfer(session);
        if (detailed)
            session.Timing.GatherEntities = Stopwatch.GetTimestamp() - start;

        _playerManager.GetPlayerStates(session.FromTick, session.PlayerStates);
        // FromTick is the real ACK for deltas, or zero for a full resynchronization.
        // A stalled client's retained history must not be resent to healthy clients.
        _deletionHistory.CopySince(session.FromTick, session.Deletions);

        // lastAck varies with each client based on lag and such, we can't just make 1 global state and send it to everyone

#if DEBUG
        // Keep the duplicate-state assertion without allocating a LINQ iterator and a
        // fresh hash set for every recipient on every tick.
        var stateEntities = _stateEntityAssertions ??= new();
        stateEntities.Clear();
        try
        {
            foreach (var entityState in session.States)
            {
                var unique = stateEntities.Add(entityState.NetEntity);
                DebugTools.Assert(unique);
            }
        }
        finally
        {
            stateEntities.Clear();
            // A one-off full-world resync must not permanently size every worker's scratch.
            if (stateEntities.EnsureCapacity(0) > 8192) _stateEntityAssertions = null;
        }
#endif
        var state = new GameState(
            session.FromTick,
            _gameTiming.CurTick,
            Math.Max(session.LastInput, session.LastMessage),
            session.States,
            session.PlayerStates,
            session.Deletions);

        session.ForceSendReliably = session.FromTick == GameTick.Zero || session.RequestedFull || session.Grids.Paced
            || _gameTiming.CurTick > session.LastReceivedAck + (uint) ForceAckThreshold
            || session.NeedsEarlyRecovery(_gameTiming.CurTick, _gameTiming.TickRate);

        session.LastSerializedTick = _gameTiming.CurTick;

        return state;
    }

    private void UpdateSession(PvsSession session)
    {
        session.PreviousVisibleCount = 0;
        session.DeferredUpdates = 0;
        session.SuppressUpdateBudget = false;
        DebugTools.AssertEqual(session.LeftView.Count, 0);
        DebugTools.AssertEqual(session.LeftViewChunkEntities.Count, 0);
        DebugTools.AssertEqual(session.PlayerStates.Count, 0);
        DebugTools.AssertEqual(session.States.Count, 0);
        DebugTools.Assert(CullingEnabled && !session.DisableCulling || session.Chunks.Count == 0);
        DebugTools.AssertNull(session.ToSend);

        session.FromTick = session.RequestedFull ? GameTick.Zero : session.LastReceivedAck;
        session.LastInput = _input.GetLastInputCommand(session.Session);
        session.LastMessage = _netEntMan.GetLastMessageSequence(session.Session);
        session.VisMask = session.ViewerMask;

        if (!CullingEnabled || session.DisableCulling)
            return;

        var chunkSet = session.ChunkSet;
        var chunks = session.Chunks;
        var distances = session.ChunkDistanceSq;

        DebugTools.AssertEqual(chunks.Count, 0);

        distances.Clear();
        distances.EnsureCapacity(chunkSet.Count);
        chunks.EnsureCapacity(chunkSet.Count);

        // Assemble list of chunks and their distances to the nearest eye.
        foreach(var chunk in chunkSet)
        {
            var dist = float.MaxValue;
            var chebDist = float.MaxValue;

            DebugTools.Assert(!chunk.UpdateQueued);
            DebugTools.Assert(!chunk.Dirty);

            foreach (var viewer in session.ViewerData)
            {
                var pos = viewer.Coordinates;
                var scale = viewer.Scale;
                if (pos.MapId != chunk.Position.MapId)
                    continue;

                dist = Math.Min(dist, (pos.Position - chunk.Position.Position).LengthSquared());

                var relative = Vector2.Transform(pos.Position, chunk.InvWorldMatrix)  - chunk.Centre;

                relative = Vector2.Abs(relative);
                chebDist = Math.Min(chebDist, Math.Max(relative.X, relative.Y) / scale);
            }

            distances.Add(dist);
            chunks.Add((chunk, chebDist));
        }

        // Sort chunks based on distances
        CollectionsMarshal.AsSpan(distances).Sort(CollectionsMarshal.AsSpan(chunks));

        session.ToSend = _entDataListPool.Get();

        // A transport deferral may have left several ticks without visibility work.
        if (session.PreviouslySent.TryGetValue(session.LastSerializedTick, out var lastSent))
            session.LastSent = (session.LastSerializedTick, _gameTiming.CurTick, lastSent);
    }

    private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs e)
    {
        if (e.NewStatus == SessionStatus.Disconnected)
            _disconnected.Add(e.Session);
    }

    private void ClearSendHistory(PvsSession session)
    {
        session.QueuedAck = false;
        session.StateStream?.Dispose();
        session.StateStream = null;

        if (session.Overflow != null)
            _entDataListPool.Return(session.Overflow.Value.SentEnts);
        session.Overflow = null;

        foreach (var visSet in session.PreviouslySent.Values)
        {
            _entDataListPool.Return(visSet);
        }

        session.PreviouslySent.Clear();
        session.LastSent = null;
        session.LastSerializedTick = GameTick.Zero;
    }
}
