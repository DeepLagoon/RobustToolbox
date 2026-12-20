using System;
using System.Globalization;
using System.Text;
using Lidgren.Network;
using Robust.Shared.Network;

namespace Robust.Server;

internal sealed partial class ServerTickTiming
{
    private struct PvsSizeBucket
    {
        public long Full, Forced, Delta;
    }

    private readonly PvsSizeBucket[] _pvsSizes = new PvsSizeBucket[6];
    private long _pvsAdmissionBudget, _pvsReliableSlots, _pvsWaitSnapshot, _pvsWaitAdmission, _pvsWaitRecovery;
    private long _pvsAdmitted, _pvsQueueFull, _pvsTooLarge, _pvsDisconnected, _pvsDropped;
    private long _pvsSnapshotAcks, _pvsSnapshotAckTotal, _pvsSnapshotAckMax;
    private long _pvsAckApply, _pvsPack, _pvsCompress, _pvsAboveMtu, _pvsReliable, _pvsAboveMtuUnreliable;

    private void RecordPvsTransport(in PvsSessionTiming sample)
    {
        _pvsAckApply += sample.ApplyAck;
        if (sample.SnapshotAcknowledged)
        {
            _pvsSnapshotAcks++;
            _pvsSnapshotAckTotal += sample.SnapshotAckTime;
            _pvsSnapshotAckMax = Math.Max(_pvsSnapshotAckMax, sample.SnapshotAckTime);
        }

        switch (sample.TransportBlock)
        {
            case NetManager.StateSendBlock.AdmissionBudget: _pvsAdmissionBudget++; break;
            case NetManager.StateSendBlock.ReliableSlots: _pvsReliableSlots++; break;
        }
        if (sample.WaitingForSnapshot) _pvsWaitSnapshot++;
        if (sample.WaitingForAdmission) _pvsWaitAdmission++;
        if (sample.WaitingForRecovery) _pvsWaitRecovery++;

        _pvsPack += sample.Pack;
        _pvsCompress += sample.Compress;
        if (!sample.AdmissionMeasured)
            return;

        switch (sample.Admission)
        {
            case NetSendResult.Sent:
            case NetSendResult.Queued: _pvsAdmitted++; break;
            case NetSendResult.QueueFull: _pvsQueueFull++; break;
            case NetSendResult.MessageTooLarge: _pvsTooLarge++; break;
            case NetSendResult.FailedNotConnected: _pvsDisconnected++; break;
            case NetSendResult.Dropped: _pvsDropped++; break;
        }
        if (sample.Mtu == 0 || sample.EncryptedBytes == 0)
            return;

        if (sample.Reliable) _pvsReliable++;
        if (sample.ExceedsMtu)
        {
            _pvsAboveMtu++;
            if (!sample.Reliable) _pvsAboveMtuUnreliable++;
        }

        var index = sample.EncryptedBytes switch
        {
            <= 512 => 0,
            <= 1024 => 1,
            <= 8192 => 2,
            <= 65536 => 3,
            <= 262144 => 4,
            _ => 5,
        };
        ref var bucket = ref _pvsSizes[index];
        if (sample.Full) bucket.Full++;
        else if (sample.Forced) bucket.Forced++;
        else bucket.Delta++;
    }

    private void AppendPvsTransportSummary(StringBuilder msg)
    {
        msg.Append(CultureInfo.InvariantCulture, $" pvs_wait_recovery_ack={_pvsWaitRecovery}");
        msg.Append(CultureInfo.InvariantCulture,
            $" pvs_ack_apply_worker_ms={_pvsAckApply * MillisecondsPerTimestamp:F2} pvs_pack_worker_ms={_pvsPack * MillisecondsPerTimestamp:F2} pvs_compress_worker_ms={_pvsCompress * MillisecondsPerTimestamp:F2} pvs_wait_admission_budget={_pvsAdmissionBudget} pvs_wait_reliable_slots={_pvsReliableSlots} pvs_wait_snapshot_ack={_pvsWaitSnapshot} pvs_admitted={_pvsAdmitted} pvs_wait_after_refusal={_pvsWaitAdmission} pvs_refused_budget={_pvsQueueFull} pvs_refused_size={_pvsTooLarge} pvs_send_disconnected={_pvsDisconnected} pvs_send_dropped={_pvsDropped} pvs_reliable={_pvsReliable} pvs_above_mtu={_pvsAboveMtu} pvs_above_mtu_unreliable={_pvsAboveMtuUnreliable} pvs_snapshot_acks={_pvsSnapshotAcks} pvs_snapshot_ack_sum_ms={_pvsSnapshotAckTotal * MillisecondsPerTimestamp:F2} pvs_snapshot_ack_max_ms={_pvsSnapshotAckMax * MillisecondsPerTimestamp:F2}");
    }

    private void LogPvsTransportSizes()
    {
        string[] labels = ["0-512", "513-1024", "1025-8192", "8193-65536", "65537-262144", "262145+"];
        for (var i = 0; i < _pvsSizes.Length; i++)
        {
            var bucket = _pvsSizes[i];
            if (bucket.Full + bucket.Forced + bucket.Delta == 0)
                continue;

            EmitPerformanceLine(FormattableString.Invariant(
                $"Performance PVS payload size: encrypted_bytes={labels[i]} full={bucket.Full} forced_delta={bucket.Forced} ordinary_delta={bucket.Delta}"));
        }
    }

    private void ResetPvsTransportSummary()
    {
        _pvsAdmissionBudget = _pvsReliableSlots = _pvsWaitSnapshot = _pvsWaitAdmission = _pvsWaitRecovery = 0;
        _pvsAdmitted = _pvsQueueFull = _pvsTooLarge = _pvsDisconnected = _pvsDropped = 0;
        _pvsSnapshotAcks = _pvsSnapshotAckTotal = _pvsSnapshotAckMax = 0;
        _pvsAckApply = _pvsPack = _pvsCompress = _pvsAboveMtu = _pvsReliable = _pvsAboveMtuUnreliable = 0;
        Array.Clear(_pvsSizes);
    }
}
