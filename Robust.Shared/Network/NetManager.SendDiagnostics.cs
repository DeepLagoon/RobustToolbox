using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Channels;

namespace Robust.Shared.Network;

public sealed partial class NetManager
{
    [Flags]
    private enum EncryptionQueueLimit
    {
        None = 0,
        ConnectionBytes = 1,
        ServerBytes = 2,
        MessageSlots = 4,
        Closed = 8,
    }

    private readonly record struct EncryptionRejection(EncryptionQueueLimit Limit, long ConnectionBytes, long ServerBytes);

    private readonly record struct EncryptionQueueSnapshot(
        int QueuedSlots,
        int SlotLimit,
        KeyValuePair<Type, PendingEncryptionMessages>[] Pending);

    private readonly record struct PendingEncryptionMessages(int Count, long Bytes);

    private sealed class EncryptionQueueDiagnostics(ChannelReader<EncryptChannelItem> reader, int slotLimit)
    {
        private readonly Dictionary<Type, PendingEncryptionMessages> _pending = new();
        private long _nextUnreliableLog;

        public bool Closed;

        // Include the message being processed. Its reservation is held until the worker finishes.
        // Callers hold this instance's lock around admission, reservation release, and snapshots.
        public void Add(Type type, int bytes)
        {
            _pending.TryGetValue(type, out var pending);
            _pending[type] = new PendingEncryptionMessages(pending.Count + 1, pending.Bytes + bytes);
        }

        public void Remove(Type type, int bytes)
        {
            var pending = _pending[type];
            if (pending.Count == 1)
                _pending.Remove(type);
            else
                _pending[type] = new PendingEncryptionMessages(pending.Count - 1, pending.Bytes - bytes);
        }

        public EncryptionQueueSnapshot Snapshot() => new(reader.Count, slotLimit, _pending.ToArray());

        public bool ShouldLogUnreliableRejection()
        {
            var now = Stopwatch.GetTimestamp();
            if (now < _nextUnreliableLog)
                return false;

            _nextUnreliableLog = now + 10 * Stopwatch.Frequency;
            return true;
        }
    }

    private void LogEncryptionRejection(
        NetChannel channel,
        Type messageType,
        EncryptChannelItem item,
        int payloadBytes,
        EncryptionRejection rejection,
        EncryptionQueueSnapshot queue)
    {
        var limits = rejection.Limit.ToString().Replace(", ", "+", StringComparison.Ordinal);
        var byCount = rejection.Limit == EncryptionQueueLimit.MessageSlots;
        var pending = FormatPendingEncryptionMessages(queue.Pending, byCount);
        var globalPending = "";
        if ((rejection.Limit & EncryptionQueueLimit.ServerBytes) != 0)
        {
            // Sample other connections one at a time. Never hold multiple queue locks.
            var serverPending = new List<KeyValuePair<Type, PendingEncryptionMessages>>(queue.Pending);
            foreach (var other in _encryptionQueues.Keys)
            {
                if (other == channel.EncryptionDiagnostics)
                    continue;

                lock (other)
                    serverPending.AddRange(other.Snapshot().Pending);
            }

            globalPending = $" server_pending_sample={FormatPendingEncryptionMessages(serverPending, false)}";
        }

        _logger.Warning(
            $"Encryption send queue rejected message: limit={limits} connection={channel.ConnectionId} " +
            $"message={messageType.FullName} event={(item.DiagnosticType == messageType ? "-" : item.DiagnosticType?.FullName)} " +
            $"delivery={item.Method} sequence_channel={item.SequenceChannel} payload_bytes={payloadBytes} " +
            $"buffer_bytes={item.Capacity} connection_attempted_bytes={rejection.ConnectionBytes}/{EncryptionConnectionByteLimit} " +
            $"server_attempted_bytes={rejection.ServerBytes}/{EncryptionServerByteLimit} " +
            $"queued_slots_sample={queue.QueuedSlots}/{queue.SlotLimit} connection_pending={pending}{globalPending}");
    }

    private static string FormatPendingEncryptionMessages(
        IEnumerable<KeyValuePair<Type, PendingEncryptionMessages>> pending,
        bool byCount)
    {
        var groups = pending
            .GroupBy(entry => entry.Key)
            .Select(group => (Type: group.Key, Count: group.Sum(entry => entry.Value.Count), Bytes: group.Sum(entry => entry.Value.Bytes)))
            .OrderByDescending(group => byCount ? group.Count : group.Bytes)
            .ThenBy(group => group.Type.FullName, StringComparer.Ordinal)
            .ToArray();

        const int shownTypes = 8;
        var types = string.Join(", ", groups.Take(shownTypes)
            .Select(group => $"{group.Type.FullName}(count={group.Count},bytes={group.Bytes})"));
        return $"[count={groups.Sum(group => group.Count)},bytes={groups.Sum(group => group.Bytes)}," +
               $"other_types={Math.Max(0, groups.Length - shownTypes)},top=[{types}]]";
    }
}
