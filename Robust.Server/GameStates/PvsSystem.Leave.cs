using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Prometheus;
using Robust.Shared.Enums;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Partial class for handling entities leaving a player's pvs range.
internal sealed partial class PvsSystem
{
    private WaitHandle? _leaveTask;
    private int _nextLeave;

    private void ProcessLeavePvs()
    {
        if (!CullingEnabled || _sessions.Length == 0)
            return;

        DebugTools.AssertNull(_leaveTask);
        _nextLeave = -1;

        if (_async)
        {
            _leaveTask = _parallelMgr.Process(_leaveJob, _leaveJob.Count);
            return;
        }

        using var _ = Histogram.WithLabels("Process Leave").NewTimer();
        _parallelMgr.ProcessNow(_leaveJob, _leaveJob.Count);
    }

    /// <summary>
    /// Figure out what entities are no longer visible to the client. These entities are sent reliably to the client
    /// in a separate net message. This has to be called after EntityData.LastSent is updated.
    /// </summary>
    private void ProcessLeavePvs(PvsSession session)
    {
        if (session.DisableCulling || session.Session.Status != SessionStatus.InGame)
            return;

        if (session.LastSent == null)
            return;

        var (previousTick, toTick, lastSent) = session.LastSent.Value;

        var sessionData = session.DataMemory;
        var metadata = _metadataMemory.GetSpan();
        foreach (var intPtr in CollectionsMarshal.AsSpan(lastSent))
        {
            ref var meta = ref metadata[intPtr.Index];
            if (!meta.MatchesSnapshot(previousTick))
                continue;

            ref var data = ref sessionData.GetRef(intPtr.Index);
            if (data.LastSeen == toTick)
                continue;

            DebugTools.Assert(_assignedEnts.Contains(intPtr));
            if (meta.IsChunkEntity)
                session.LeftViewChunkEntities.Add(meta.NetEntity);
            else
                session.LeftView.Add(meta.NetEntity);

            data.LastLeftView = toTick;
            // The ACK path ignores visibility received before this departure,
            // so re-entry can safely use EntityLastAcked without this dictionary.
            session.PendingUpdates.Remove(intPtr);
        }

        if (session.LeftView.Count == 0 && session.LeftViewChunkEntities.Count == 0)
            return;

        var pvsMessage = new MsgStateLeavePvs
        {
            Entities = session.LeftView,
            ChunkEntities = session.LeftViewChunkEntities,
            Tick = toTick,
        };

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session.Session.Status == SessionStatus.InGame && session.Channel != null)
            _netMan.ServerSendMessage(pvsMessage, session.Channel);

        session.LeftView.Clear();
        session.LeftViewChunkEntities.Clear();
    }

    private record struct PvsLeaveJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 1;
        private PvsSystem _pvs = _pvs;
        public int Count => Math.Min(_pvs._sessions.Length, _pvs._parallelMgr.ParallelProcessCount);


        public void Execute(int _)
        {
            while (true)
            {
                var index = Interlocked.Increment(ref _pvs._nextLeave);
                if (index >= _pvs._sessions.Length)
                    return;
                try
                {
                    _pvs.ProcessLeavePvs(_pvs._sessions[index]);
                }
                catch (Exception e)
                {
                    _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while processing pvs-leave messages.");
#if !EXCEPTION_TOLERANCE
                    throw;
#endif
                }
            }
        }
    }
}
