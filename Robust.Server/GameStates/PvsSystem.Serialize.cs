using System;
using System.Threading;
using System.Threading.Tasks;
using Prometheus;
using Lidgren.Network;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    [Dependency] private IRobustSerializer _serializer = default!;
    private readonly Robust.Server.Serialization.PvsGridPayload _gridPayloads = new();
    private readonly PvsMovementPayload _movementPayloads = new();
    private PvsLane[] _lanes = [];

    // Each lane receives one batch at a time. Both hand-offs use kernel events.
    // Wait for all lanes even after a failure, before clearing frame-local state.
    private sealed class PvsLane : IDisposable
    {
        private readonly AutoResetEvent _wake = new(false);
        private readonly AutoResetEvent _done = new(false);
        private readonly Thread _thread;
        private PvsSerializeJob? _job;
        private volatile bool _stopping;
        private ExecutionContext? _context;

        public PvsLane()
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "PVS serializer" };
            _thread.UnsafeStart();
        }

        public void Start(PvsSerializeJob job, ExecutionContext? context)
        {
            _context = context;
            Interlocked.Exchange(ref _job, job);
            _wake.Set();
        }

        private void Loop()
        {
            while (true)
            {
                _wake.WaitOne();
                if (_stopping)
                    return;
                // A stale wake-up may acquire a newer assignment. The new
                // frame publishes the execution context ahead of the job.
                if (Interlocked.Exchange(ref _job, null) is not { } job)
                    continue;
                try
                {
                    if (_context is { } ctx)
                        ExecutionContext.Run(ctx, static o => ((PvsSerializeJob) o!).Execute(), job);
                    else
                        job.Execute();
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref job.Error, e, null);
                }
                finally
                {
                    _context = null;
                    _done.Set();
                }
            }
        }

        // The caller has exhausted the index range or observed an error.
        // Withdraw only an unclaimed assignment. A worker owning an index
        // has already cleared _job and must reach the completion barrier.
        public bool Wait()
        {
            if (Interlocked.Exchange(ref _job, null) != null)
            {
                _context = null;
                return true;
            }
            _done.WaitOne();
            return false;
        }

        public void Dispose()
        {
            _stopping = true;
            _wake.Set();
            _thread.Join();
            _done.Dispose();
            _wake.Dispose();
        }
    }

    private void StopPvsLanes()
    {
        foreach (var lane in _lanes)
            lane.Dispose();
        _lanes = [];
    }

    private void GrowPvsLanes(int size)
    {
        var next = new PvsLane[size];
        _lanes.CopyTo(next, 0);
        var i = _lanes.Length;
        try
        {
            for (; i < size; i++)
                next[i] = new PvsLane();
        }
        catch
        {
            while (i > _lanes.Length)
                next[--i].Dispose();
            throw;
        }
        _lanes = next;
    }

    private bool _measurePvs;
    private bool _detailPvs;
    private int _componentSampleSession = -2;
    private int _pvsDiagnosticGeneration;
    private long _replayTiming;
    private PvsSerializeJob? _serializeJob;
    private Task[] _serializeTasks = Array.Empty<Task>();

    /// <summary>
    /// Get and serialize <see cref="GameState"/> objects for each player. Compressing & sending the states is done later.
    /// </summary>
    private void SerializeStates()
    {
        using var _ = Histogram.WithLabels("Serialize States").NewTimer();
        _oldestAck = GameTick.MaxValue.Value;
        var job = _serializeJob ??= new PvsSerializeJob(this);
        var count = _sessions.Length + 1;
        job.Reset(count);
        var workers = Math.Min(count, _parallelMgr.ParallelProcessCount);
        var useLanes = workers > 1 && count >= 5;
        if (useLanes && _lanes.Length < workers - 1)
            GrowPvsLanes(workers - 1);
        var issued = 0;
        if (!useLanes && _serializeTasks.Length != workers - 1)
        {
            Array.Resize(ref _serializeTasks, workers - 1);
            Array.Fill(_serializeTasks, Task.CompletedTask);
        }
        try
        {
            if (!_onDemandStates && HasLargeDeltas(_sessions))
                PreparePositionDeltas();
            _frameSnapshots = _onDemandStates && !(_detailPvs && _componentSampleSession >= 0);
            _batchActive = _sessions.Length >= CandidateMinimumViewers && _pvsOverride.HasBatchStates &&
                !(_detailPvs && _componentSampleSession >= 0);
            if (useLanes)
            {
                var ctx = ExecutionContext.Capture();
                for (; issued < workers - 1; issued++)
                    _lanes[issued].Start(job, ctx);
            }
            else
            {
                for (var i = 0; i < _serializeTasks.Length; i++)
                    _serializeTasks[i] = Task.Run(job.RunWorker);
            }
            job.Execute();
        }
        finally
        {
            try
            {
                if (useLanes)
                {
                    for (var i = 0; i < issued; i++)
                        _lanes[i].Wait();
                }
                else
                    Task.WaitAll(_serializeTasks);
            }
            finally
            {
                if (_positionDeltas.Count != 0 || _batchActive || _frameSnapshots)
                    _movementPayloads.Clear();
                _frameSnapshots = false;
                if (_batchActive)
                {
                    _batchActive = false;
                    Array.Clear(_batchComponents);
                }
                _positionDeltas.Clear();
                _gridPayloads.Clear();
            }
        }
        if (job.Error != null)
            throw new AggregateException(job.Error);
    }

    private sealed class PvsSerializeJob
    {
        private readonly PvsSystem _pvs;
        private int _next;
        private int _count;
        public Exception? Error;
        public readonly Action RunWorker;

        public PvsSerializeJob(PvsSystem pvs)
        {
            _pvs = pvs;
            RunWorker = Execute;
        }

        public void Reset(int count)
        {
            _next = -1;
            _count = count;
            Error = null;
        }

        public void Execute()
        {
            while (Volatile.Read(ref Error) == null)
            {
                var index = Interlocked.Increment(ref _next);
                if (index >= _count)
                    return;
                try
                {
                    _pvs.SerializeState(index - 1);
                }
                catch (Exception e)
                {
                    Interlocked.CompareExchange(ref Error, e, null);
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session (or update the current replay).
    /// </summary>
    private void SerializeState(int i)
    {
        try
        {
            var guid = i >= 0 ? _sessions[i].Session.UserId.UserId : default;
            ServerGameStateManager.PvsEventSource.Log.WorkStart(_gameTiming.CurTick.Value, i, guid);

            if (i >= 0)
                SerializeSessionState(_sessions[i], i == _componentSampleSession);
            else
            {
                var start = _measurePvs ? Stopwatch.GetTimestamp() : 0;
                _replay.Update();
                if (_measurePvs)
                    _replayTiming = Stopwatch.GetTimestamp() - start;
            }

            ServerGameStateManager.PvsEventSource.Log.WorkStop(_gameTiming.CurTick.Value, i, guid);
        }
        catch (Exception e) // Catch EVERY exception
        {
            var source = i >= 0 ? _sessions[i].Session.ToString() : "replays";
            Log.Log(LogLevel.Error, e, $"Caught exception while serializing game state for {source}.");
#if !EXCEPTION_TOLERANCE
            throw;
#endif
        }
    }

    /// <summary>
    /// Get and serialize a <see cref="GameState"/> for a single session.
    /// </summary>
    private void SerializeSessionState(PvsSession data, bool sampleComponents = false)
    {
        data.Timing = default;
        if (_measurePvs)
            data.Timing = new PvsSessionTiming
            {
                Tick = _gameTiming.CurTick, Measured = true, Detailed = _detailPvs,
                Generation = _pvsDiagnosticGeneration, SampleComponents = sampleComponents,
                SessionId = data.DiagnosticId,
                AckLag = _gameTiming.CurTick.Value - data.LastReceivedAck.Value,
            };
        // Preparation is shared by the frame, not repeated for each recipient.
        if (_detailPvs && ReferenceEquals(data, _sessions[0]))
        {
            data.Timing.CommonPreparation = _commonPreparationTicks;
            data.Timing.CommonPreparedSlots = _commonSlotsUsed;
            data.Timing.CommonBaselines = _commonStateBaselines.Count;
        }
        // This session's previous worker result has already been consumed after WaitSendTask.
        data.ComponentTimings?.Clear();
        if (sampleComponents) data.Timing.Components = data.ComponentTimings ??= new();

        if (data.QueuedAck)
        {
            var ackStart = _measurePvs ? Stopwatch.GetTimestamp() : 0;
            ProcessSessionQueuedAck(data);
            if (_measurePvs)
                data.Timing.ApplyAck = Stopwatch.GetTimestamp() - ackStart;
        }

        data.TrackFullHistory(_gameTiming.TickRate);
        var awaitingSnapshot = data.LastReceivedAck < data.PendingSnapshotTick;
        if (!awaitingSnapshot)
            data.EarlySnapshotRetryTick = null;
        if (!awaitingSnapshot && data.PendingSnapshotTimestamp != 0)
        {
            if (_measurePvs && data.LastGameStateAckTimestamp >= data.PendingSnapshotTimestamp)
            {
                data.Timing.SnapshotAcknowledged = true;
                data.Timing.SnapshotAckTime = data.LastGameStateAckTimestamp - data.PendingSnapshotTimestamp;
            }
            data.PendingSnapshotTimestamp = 0;
        }

        // Start new work when a logical send can be admitted and the window can
        // make progress. Large admitted groups can drain across many windows.
        var drained = true;
        var transportBlock = data.Channel is DummyChannel
            ? NetManager.StateSendBlock.None
            : NetManager.CheckStateSendCapacity(data.Channel, data.LastWireBytes, out drained);
        var transportBlocked = transportBlock != NetManager.StateSendBlock.None;
        // A fragmented snapshot can take longer than the retry interval to drain. Give its
        // real game-state ACK time to arrive after the transport becomes writable; otherwise
        // we enqueue another full snapshot just before acknowledging the previous one.
        if (transportBlocked && awaitingSnapshot)
            data.SnapshotRetryTick = _gameTiming.CurTick + SnapshotRetrySeconds * _gameTiming.TickRate;

        // Do not race a large transfer with a duplicate. The normal retry deadline
        // stays in force if unrelated traffic never leaves the window completely empty.
        if (data.EarlySnapshotRetryTick != null && !drained)
            data.EarlySnapshotRetryTick = _gameTiming.CurTick + FirstSnapshotRetryDelay(_gameTiming.TickRate, data.Channel.Ping);

        var waitingForRetry = awaitingSnapshot && _gameTiming.CurTick < data.SnapshotRetryTick &&
            (data.EarlySnapshotRetryTick == null || _gameTiming.CurTick < data.EarlySnapshotRetryTick);
        if (data.AdmissionRetry.Expired(_gameTiming.CurTick))
            DisconnectAfterPvsBackpressure(data);
        var waitingForAdmission = data.AdmissionRetry.Waiting(_gameTiming.CurTick);
        var waitingForRecovery = data.WaitingForRecovery(_gameTiming.CurTick, _gameTiming.TickRate, ForceAckThreshold);
        if (transportBlocked || waitingForRetry || waitingForAdmission || waitingForRecovery)
        {
            data.Timing.Deferred = true;
            data.Timing.TransportBlock = transportBlock;
            data.Timing.WaitingForSnapshot = waitingForRetry;
            data.Timing.WaitingForAdmission = waitingForAdmission;
            data.Timing.WaitingForRecovery = waitingForRecovery;
            // A deferred receiver must retain its unacknowledged deletion history.
            InterlockedHelper.Min(ref _oldestAck, data.RetainHistorySince(data.LastReceivedAck).Value);
            data.ClearState();
            data.LastSent = null;
            return;
        }

        try
        {
            var start = _measurePvs ? Stopwatch.GetTimestamp() : 0;
            var state = ComputeSessionState(data);
            if (_measurePvs)
            {
                data.Timing.Build = Stopwatch.GetTimestamp() - start;
                data.Timing.Entities = data.States.Count;
                data.Timing.Chunks = data.Chunks.Count;
                data.Timing.Viewers = data.Viewers.Length;
                data.Timing.Full = data.RequestedFull || data.FromTick == GameTick.Zero;
                data.Timing.DeferredUpdates = data.DeferredUpdates;
                data.Timing.PendingUpdates = data.PendingUpdates.Count;
            }
            InterlockedHelper.Min(ref _oldestAck, data.RetainHistorySince(data.FromTick).Value);
            DebugTools.AssertEqual(data.StateStream, null);

            // PVS benchmarks use dummy sessions.
            // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
            if (data.Session.Channel is not DummyChannel)
            {
                start = _measurePvs ? Stopwatch.GetTimestamp() : 0;
                // Publish only a complete payload. A throwing writer must not hand a
                // partially serialized stream to the asynchronous send job.
                var stream = data.RentPayload();
                try
                {
                    // Coalesce the codec's varint/field writes into worker-local blocks.
                    // Flush before publishing, and discard buffered bytes on failure.
                    using (var buffer = PvsWriteBuffer.Rent(stream, data.States.Count >= LargeStateEntityCount))
                    {
                        if (_positionDeltas.Count != 0 || _batchActive || _frameSnapshots)
                            buffer.MovementPayload = _movementPayloads;
                        if (_sessions.Length >= 4 && data.Grids.GridCount >= 4 && _gridPayloads.CanShare())
                            buffer.GridPayload = _gridPayloads;
                        _serializer.SerializeDirect(buffer, state);
                        buffer.Flush();
                    }
                    data.StateStream = stream;
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
                if (_measurePvs)
                {
                    data.Timing.Write = Stopwatch.GetTimestamp() - start;
                    data.Timing.Bytes = data.StateStream.Length;
                }
            }

            ClearSessionState(data);
        }
        catch
        {
            ClearSessionState(data);
            // A builder may fail before transferring this list into ACK history.
            if (data.ToSend is { } unsent)
            {
                data.ToSend = null;
                _entDataListPool.Return(unsent);
            }
            data.LastSent = null;
            // Retry from the real ACK and retain its deletion baseline. Failure is
            // not a full-resync request: that would also require resetting the
            // per-entity ACK history on the game thread.
            InterlockedHelper.Min(ref _oldestAck, data.RetainHistorySince(data.LastReceivedAck).Value);
            throw;
        }
    }
}
