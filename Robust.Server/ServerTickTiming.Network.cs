using System;
using System.Globalization;
using System.Text;
using Robust.Shared.Network;
using Robust.Shared.Timing;

namespace Robust.Server;

internal sealed partial class ServerTickTiming
{
    private InputTiming _pendingInput, _tickInput, _slowInput, _peakInput;
    private GameTick _peakInputTick;
    private long _maxQueued, _betweenTicksPasses;
    private double _maxQueueAge;
    private EntityNetTiming _tickEntityNet, _slowEntityNet;

    internal void RecordPacketDrain(in NetManager.PacketDrainSample pass, bool betweenTicks = false)
    {
        _pendingInput.Passes++;
        if (betweenTicks)
            _pendingInput.BetweenTicksPasses++;
        _pendingInput.Duration += pass.Duration;
        _pendingInput.Messages += pass.Messages;
        _pendingInput.Data += pass.DataMessages;
        _pendingInput.Payload += pass.PayloadBytes;
        _pendingInput.Waiting = Math.Max(_pendingInput.Waiting, pass.Remaining);
        _pendingInput.Oldest = Math.Max(_pendingInput.Oldest, pass.OldestSeconds);
        _pendingInput.OldestDataAtStart = Math.Max(_pendingInput.OldestDataAtStart, pass.OldestDataAtStartSeconds);
        _pendingInput.SocketPending = Math.Max(_pendingInput.SocketPending, pass.SocketPendingBytes);
        _pendingInput.OutgoingReserved = Math.Max(_pendingInput.OutgoingReserved, pass.OutgoingReservedBytes);
        _pendingInput.CountLimited += pass.CountLimited;
        _pendingInput.BytesLimited += pass.BytesLimited;
        _pendingInput.TimeLimited += pass.TimeLimited;
    }

    internal void RecordEntityNet(in EntityNetTiming sample)
    {
        _tickEntityNet = sample;
    }

    private void BeginNetworkDiagnostics()
    {
        _tickInput = _pendingInput;
        _pendingInput = default;
        _tickEntityNet = default;
    }

    private void CaptureSlowNetworkDiagnostics()
    {
        _slowInput = _tickInput;
        _slowEntityNet = _tickEntityNet;
    }

    private void AppendSlowNetworkDiagnostics(StringBuilder msg)
    {
        _slowInput.Append(msg, "input");
        if (_slowEntityNet.Handled == 0)
            return;

        msg.Append(CultureInfo.InvariantCulture,
            $" entitynet_queued_start={_slowEntityNet.Queued} entitynet_handled={_slowEntityNet.Handled} entitynet_queued_end={_slowEntityNet.Remaining} entitynet_slowest_type={_slowEntityNet.SlowestType?.FullName} entitynet_slowest_ms={_slowEntityNet.Slowest * MillisecondsPerTimestamp:F3} entitynet_slowest_source={(_slowEntityNet.FromInputPacket ? "input_batch" : "entity_message")} entitynet_slowest_source_tick={_slowEntityNet.SourceTick.Value}");
    }

    private void CapturePeakInput(GameTick tick)
    {
        _maxQueued = Math.Max(_maxQueued, _tickInput.Waiting);
        _maxQueueAge = Math.Max(_maxQueueAge, _tickInput.Oldest);
        _betweenTicksPasses += _tickInput.BetweenTicksPasses;
        if (_tickInput.Duration <= _peakInput.Duration)
            return;

        _peakInput = _tickInput;
        _peakInputTick = tick;
    }

    private void AppendPeakInput(StringBuilder msg)
    {
        if (_peakInput.Passes == 0)
            return;

        msg.Append(CultureInfo.InvariantCulture, $" peak_input_next_tick={_peakInputTick.Value}");
        _peakInput.Append(msg, "peak_input");
        msg.Append(CultureInfo.InvariantCulture,
            $" input_window_queued_max={_maxQueued} input_window_oldest_queued_max_ms={_maxQueueAge * 1000:F3} input_between_ticks_passes={_betweenTicksPasses}");
    }

    private void ResetNetworkDiagnostics()
    {
        _peakInput = default;
        _peakInputTick = default;
        _maxQueued = _betweenTicksPasses = 0;
        _maxQueueAge = 0;
    }

    private struct InputTiming
    {
        public long Passes, BetweenTicksPasses, Duration, Messages, Data, Payload, Waiting, CountLimited, BytesLimited, TimeLimited;
        public long SocketPending, OutgoingReserved;
        public double Oldest, OldestDataAtStart;

        public readonly void Append(StringBuilder msg, string prefix)
        {
            msg.Append(CultureInfo.InvariantCulture,
                $" {prefix}_passes={Passes} {prefix}_drain_ms={Duration * MillisecondsPerTimestamp:F3} {prefix}_messages={Messages} {prefix}_data_messages={Data} {prefix}_payload_bytes={Payload} {prefix}_queued_max={Waiting} {prefix}_oldest_queued_max_ms={Oldest * 1000:F3} {prefix}_oldest_read_data_at_start_ms={OldestDataAtStart * 1000:F3} {prefix}_count_limited={CountLimited} {prefix}_bytes_limited={BytesLimited} {prefix}_time_limited={TimeLimited} {prefix}_socket_pending_max_bytes={SocketPending} {prefix}_outgoing_reserved_max_bytes={OutgoingReserved}");
        }
    }

    internal struct EntityNetTiming
    {
        public int Queued, Handled, Remaining;
        public long Slowest;
        public Type? SlowestType;
        public GameTick SourceTick;
        public bool FromInputPacket;
    }
}
