using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code relating to acknowledging game states received by clients.
internal sealed partial class PvsSystem
{
    private int _nextDirtyChunk;

    /// <summary>
    ///     Invoked when a client ack message is received. Queues up for processing in parallel prior to sending game
    ///     state data.
    /// </summary>
    private void OnClientAck(ICommonSession session, GameTick ackedTick)
    {
        if (ackedTick >= _gameTiming.CurTick || !PlayerData.TryGetValue(session, out var sessionData))
            return;

        lock (PendingAcks)
        {
            if (ackedTick <= sessionData.LastReceivedAck || ackedTick < sessionData.FullResyncTick ||
                ackedTick < sessionData.FullHistoryFloor)
                return;

            sessionData.LastReceivedAck = ackedTick;
            sessionData.LastAckProgressTick = _gameTiming.CurTick;
            if (_tickTiming.Enabled)
                sessionData.LastGameStateAckTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            PendingAcks.Add(session);
        }
    }

    /// <summary>
    ///     Assign client acks to the worker that will build that client's next state.
    /// </summary>
    /// <param name="histogram"></param>
    private void ProcessQueuedAcks()
    {
        // ProcessDisconnections has already waited for the send job and this runs on the game thread too sooo.
        // ReSharper disable InconsistentlySynchronizedField
        if (PendingAcks.Count == 0)
            return;

        foreach (var session in PendingAcks)
        {
            if (session.Status == SessionStatus.Disconnected)
                continue;
            var data = GetOrNewPvsSession(session);
            data.QueuedAck = true;
            // Non-serialized sessions still consume ACKs without retaining a pending job.
            if (!_serializationSessions.Contains(data))
                ProcessSessionQueuedAck(data);
        }

        PendingAcks.Clear();
        // ReSharper restore InconsistentlySynchronizedField

    }

    private void ProcessSessionQueuedAck(PvsSession data)
    {
        if (!data.QueuedAck)
            return;
        data.QueuedAck = false;
        // The previous send worker has finished publishing its recovery tick.
        if (data.LastReceivedAck >= data.LastRecoverySend)
            data.LastRecoverySend = GameTick.Zero;
        try
        {
            ProcessQueuedAck(data);
        }
        catch (Exception e)
        {
            Log.Log(LogLevel.Error, e, "Caught exception while processing PVS acks.");
        }
    }

    private record struct PvsChunkJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 1;
        private PvsSystem _pvs = _pvs;
        public int Count => Math.Min(_pvs._dirtyChunks.Count, _pvs._parallelManager.ParallelProcessCount);

        public void Execute(int _)
        {
            while (true)
            {
                var index = Interlocked.Increment(ref _pvs._nextDirtyChunk);
                if (index >= _pvs._dirtyChunks.Count)
                    return;
                try
                {
                    _pvs.UpdateDirtyChunks(index);
                }
                catch (Exception e)
                {
                    _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while updating dirty PVS chunks.");
                }
            }
        }
    }

    /// <summary>
    ///     Process a given client's queued ack.
    /// </summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void ProcessQueuedAck(PvsSession session)
    {
        var ackedTick = session.LastReceivedAck;
        if (ackedTick < session.FullResyncTick)
            return;
        // An unculled receiver has no per-entity visibility history to look up.
        if (!CullingEnabled || session.DisableCulling)
        {
            session.RequestedFull = false;
            return;
        }
        List<PvsIndex>? ackedEnts;

        if (session.Overflow != null && session.Overflow.Value.Tick <= ackedTick)
        {
            var (overflowTick, overflowEnts) = session.Overflow.Value;
            session.Overflow = null;
            ackedEnts = overflowEnts;

            // A newer ACK cannot acknowledge the evicted list. It can still have an
            // exact entry in the ring, even when several ACKs arrived in one tick.
            if (overflowTick != ackedTick)
            {
                _entDataListPool.Return(overflowEnts);
                DebugTools.Assert(!session.PreviouslySent.Values.Contains(overflowEnts));
                if (!session.PreviouslySent.TryGetValue(ackedTick, out ackedEnts))
                    return;
            }
        }
        else if (!session.PreviouslySent.TryGetValue(ackedTick, out ackedEnts))
            return;

        var sessionData = session.DataMemory;
        var metadata = _metadataMemory.GetSpan();
        // Only this worker owns the session. ACKs can remove pending updates,
        // but no new ones can be added until state generation below.
        var hasPending = session.PendingUpdates.Count != 0;
        foreach (ref var intPtr in CollectionsMarshal.AsSpan(ackedEnts))
        {
            ref var slot = ref metadata[intPtr.Index];
            if (!slot.MatchesSnapshot(ackedTick))
                continue;
            ref var data = ref sessionData.GetRef(intPtr.Index);
            DebugTools.AssertNotEqual(data.LastSeen, GameTick.Zero);
            DebugTools.Assert(data.LastSeen >= ackedTick); // LastSent may equal ackedTick if the packet was sent reliably.
            // Leaving clears any deferred-update record. A late visibility ACK
            // from before that departure can no longer prove state delivery.
            // Keep the last proven baseline for re-entry, even after another ACK.
            if (ackedTick < data.LastLeftView)
                continue;
            if (hasPending)
                AcknowledgeEntityUpdate(session, intPtr, ref data, ackedTick);
            else
                data.EntityLastAcked = ackedTick;
        }

        // The client acked a tick. If they requested a full state, this ack happened some time after that, so we can safely set this to false
        session.RequestedFull = false;
    }
}
