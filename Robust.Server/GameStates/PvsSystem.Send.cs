using System;
using System.Threading;
using Lidgren.Network;
using Prometheus;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    // Bulk creation states can fill the reliable transport window several times.
    private const uint SnapshotRetrySeconds = 5;
    private int _nextSendSession;

    // The full state is reliable but MsgStateAck is not. Give a drained transport
    // at least one second and four round trips before the single early retry.
    internal static uint FirstSnapshotRetryDelay(uint tickRate, int pingMs)
    {
        var delay = (uint) Math.Clamp(pingMs * 4, 1000, 1000 * (int) SnapshotRetrySeconds);
        return (delay * tickRate + 999) / 1000;
    }

    /// <summary>
    /// Compress and send game states to connected clients.
    /// </summary>
    private void SendStates()
    {
        DebugTools.AssertNull(_sendTask);
        _sendTick = _gameTiming.CurTick;
        _nextSendSession = -1;

        if (_async)
        {
            _sendTask = _parallelManager.Process(_sendJob, _sendJob.Count);
            return;
        }

        using var _ = Histogram.WithLabels("Send States").NewTimer();
        _parallelManager.ProcessNow(_sendJob, _sendJob.Count);
    }

    private void SendSessionState(PvsSession data, ZStdCompressionContext ctx, GameTick sendTick)
    {
        var start = data.Timing.Measured ? Stopwatch.GetTimestamp() : 0;
        try
        {
            SendSessionStateCore(data, ctx, sendTick);
            // Only NetManager synchronously copies the bytes into an outgoing message.
            // Other transports can keep the message and must never see a reused stream.
            if (_netMan is NetManager && data.StateStream is { } sent)
            {
                data.StateStream = null;
                data.ReturnPayload(sent);
            }
        }
        finally
        {
            data.StateStream?.Dispose();
            data.StateStream = null;
            if (data.Timing.Measured)
                data.Timing.Send = Stopwatch.GetTimestamp() - start;
        }
    }

    private void SendSessionStateCore(PvsSession data, ZStdCompressionContext ctx, GameTick sendTick)
    {
        var stateStream = data.StateStream;

        // Snapshot pacing can intentionally skip serialization for this tick.
        if (stateStream == null && data.Session.Channel is not DummyChannel)
            return;

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (data.Session.Channel is not DummyChannel)
        {
            if (!data.Session.Channel.IsConnected)
                return;

            DebugTools.AssertNotEqual(stateStream, null);
            var msg = new MsgState
            {
                StateStream = stateStream,
                ForceSendReliably = data.ForceSendReliably,
                CompressionContext = ctx,
                MeasureCompression = data.Timing.Measured,
            };

            bool accepted;
            if (_netMan is NetManager netManager)
            {
                var admission = netManager.SendGameState(msg, data.Session.Channel, data.Timing.Measured);
                accepted = admission.Accepted;
                if (admission.Retryable &&
                    !data.AdmissionRetry.RecordRefusal(admission.Result, sendTick, _gameTiming.TickRate))
                    DisconnectAfterPvsBackpressure(data);
                if (data.Timing.Measured)
                {
                    data.Timing.Admission = admission.Result;
                    data.Timing.AdmissionMeasured = true;
                    data.Timing.Pack = admission.PackTicks;
                    data.Timing.Packing = admission.Packing;
                    data.Timing.Mtu = admission.Mtu;
                    data.Timing.ExceedsMtu = admission.ExceedsMtu;
                    data.Timing.EncryptedBytes = admission.EncryptedBytes;
                }
            }
            else
            {
                // The in-process integration transport hands a written message to its peer.
                _netMan.ServerSendMessage(msg, data.Session.Channel);
                accepted = msg.HasWritten;
            }

            if (msg.HasWritten && data.Timing.Measured)
            {
                data.Timing.WireBytes = msg.MsgSize;
                data.Timing.Compress = msg.CompressionTicks;
                data.Timing.Reliable = msg.ShouldSendReliably();
                data.Timing.Forced = data.ForceSendReliably;
            }

            if (!accepted)
                return;

            data.AdmissionRetry = default;
            data.LastWireBytes = msg.MsgSize;
            data.LastEnteringSent = data.RequestedFull ? 0 : data.Budget.EnteringSent;
            // A transport enqueue is not a full-state ACK. Keep RequestedFull
            // through the retry timeout so the client never receives a delta
            // against the pre-reset baseline while it is waiting for a full.
            if (msg.ShouldSendReliably())
            {
                if (data.FromTick == GameTick.Zero || data.Grids.Paced || msg.MsgSize >= MsgState.BulkStateThreshold)
                {
                    // A retry must not start another series of accelerated retries.
                    data.EarlySnapshotRetryTick = data.FromTick >= data.PendingSnapshotTick
                        ? sendTick + FirstSnapshotRetryDelay(_gameTiming.TickRate, data.Channel.Ping)
                        : null;
                    data.PendingSnapshotTick = sendTick;
                    data.PendingSnapshotTimestamp = data.Timing.Measured ? Stopwatch.GetTimestamp() : 0;
                    data.SnapshotRetryTick = sendTick + SnapshotRetrySeconds * _gameTiming.TickRate;
                    if (Log.IsLogLevelEnabled(LogLevel.Debug))
                        Log.Debug($"Sending bulk PVS state to {data.Session}: {data.FromTick}->{sendTick}, {msg.MsgSize} bytes, ACK {data.LastReceivedAck}.");
                }
                else if (data.ForceSendReliably)
                    data.LastRecoverySend = sendTick;
            }
        }
        else
        {
            // Always "ack" dummy sessions.
            data.LastEnteringSent = data.RequestedFull ? 0 : data.Budget.EnteringSent;
            data.RequestedFull = false;
            lock (PendingAcks)
            {
                data.LastReceivedAck = sendTick;
                PendingAcks.Add(data.Session);
            }
        }
    }

    private void DisconnectAfterPvsBackpressure(PvsSession data)
    {
        if (data.AdmissionRetry.Closing)
            return;

        data.AdmissionRetry.Closing = true;
        var reason = $"Game state delivery remained blocked ({data.AdmissionRetry.LastRefusal}). Please reconnect.";
        Log.Warning($"Closing session {data.DiagnosticId}: {reason}");
        data.Channel.Disconnect(reason);
    }

    private record struct PvsSendJob(PvsSystem _pvs) : IParallelRobustJob
    {
        public int BatchSize => 1;
        private PvsSystem _pvs = _pvs;
        public int Count => Math.Min(_pvs._sessions.Length, _pvs._parallelMgr.ParallelProcessCount);

        public void Execute(int _)
        {
            // Pull another session as soon as one finishes. Different recipients
            // send very different state sizes, so fixed ranges can leave one
            // worker holding several large sends while the others have finished.
            while (true)
            {
                var index = Interlocked.Increment(ref _pvs._nextSendSession);
                if (index >= _pvs._sessions.Length)
                    return;
                Send(index);
            }
        }

        private void Send(int index)
        {
            var data = _pvs._sessions[index];
            var resource = _pvs._threadResourcesPool.Get();

            try
            {
                _pvs.SendSessionState(data, resource.CompressionContext, _pvs._sendTick);
            }
            catch (Exception e)
            {
                _pvs.Log.Log(LogLevel.Error, e, $"Caught exception while sending mail for {data.Session}.");
#if !EXCEPTION_TOLERANCE
                throw;
#endif
            }
            finally
            {
                _pvs._threadResourcesPool.Return(resource);
            }
        }
    }
}

/// <summary>Tracks a refused state until a newly built state can enter the transport.</summary>
internal struct PvsAdmissionRetry
{
    private const int MaximumRefusals = 8;
    private const uint MaximumSeconds = 5;

    public NetSendResult LastRefusal;
    public bool Closing;
    private GameTick _nextAttempt, _deadline;
    private int _refusals;

    public bool Waiting(GameTick tick) => Closing || tick < _nextAttempt;
    public bool Expired(GameTick tick) => _refusals != 0 && tick >= _deadline;

    public bool RecordRefusal(NetSendResult result, GameTick tick, uint tickRate)
    {
        if (_refusals == 0)
            _deadline = tick + MaximumSeconds * tickRate;

        LastRefusal = result;
        _nextAttempt = tick + Math.Max(1u, tickRate / 4);
        return ++_refusals < MaximumRefusals && tick < _deadline;
    }
}
