using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Lidgren.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Utility;

namespace Robust.Shared.Network;

public sealed partial class NetManager
{
    // Encryption is relatively expensive, so we want to not do it on the main thread.
    // We can't *just* thread pool everything though, because most messages still require strict ordering guarantees.
    // For this reason, we create an "encryption channel" per player and use that to do encryption of ordered messages.

    private long _encryptionBytes;
    private const long EncryptionConnectionByteLimit = 32L * 1024 * 1024;
    private const long EncryptionServerByteLimit = 256L * 1024 * 1024;
    private readonly ConcurrentDictionary<EncryptionQueueDiagnostics, byte> _encryptionQueues = new();

    internal enum StateSendBlock : byte
    {
        None,
        AdmissionBudget,
        ReliableSlots,
    }

    internal static StateSendBlock CheckStateSendCapacity(INetChannel channel, int previousSize, out bool drained)
    {
        if (channel is not NetChannel real)
        {
            drained = channel.CanSendImmediately(NetDeliveryMethod.ReliableUnordered, 0);
            return drained ? StateSendBlock.None : StateSendBlock.ReliableSlots;
        }

        var connection = real.Connection;
        // A large initial map must not permanently suppress small subsequent deltas.
        var overhead = real.Encryption == null ? 0 : NetEncryption.EncryptionOverhead;
        var estimate = Math.Clamp(previousSize, 1024, 1024 * 1024) + overhead;
        if (!connection.CanQueueMessage(NetDeliveryMethod.ReliableUnordered, estimate))
        {
            drained = false;
            return StateSendBlock.AdmissionBudget;
        }

        // Socket retries and bytes reserved on the peer are observed separately.
        // One destination's pending datagram must not gate every PVS producer.
        connection.GetSendQueueInfo(NetDeliveryMethod.ReliableUnordered, 0, out var window, out var freeWindowSlots);
        // A writable channel can still have outstanding fragments. This is not a game-state ACK.
        drained = freeWindowSlots == window;
        return freeWindowSlots > 0 ? StateSendBlock.None : StateSendBlock.ReliableSlots;
    }

    internal struct StatePackTiming
    {
        public long Rent, Create, Write, Return;
        public int ScratchRequest, ScratchCapacity, PacketRequest, PacketCapacity;
        public long RentAllocated, CreateAllocated;
        public long BackgroundBefore, BackgroundAfter;
        public TimeSpan Pause;

        // Per-thread allocations are local to the measured call. They can also include
        // queue infrastructure, so these are hints, not global pool miss counters.
        public readonly bool RentMissLikely => ScratchCapacity > 0 && RentAllocated >= ScratchCapacity;
        public readonly bool CreateMissLikely => PacketCapacity > 0 && CreateAllocated >= PacketCapacity;
    }

    internal readonly record struct StateAdmission(NetSendResult Result, long PackTicks, int EncryptedBytes, int Mtu)
    {
        public StatePackTiming Packing { get; init; }
        public bool Accepted => Result is NetSendResult.Sent or NetSendResult.Queued;
        public bool Retryable => Result is NetSendResult.QueueFull or NetSendResult.Dropped;

        // The connected Lidgren message header is five bytes. This comparison
        // describes one datagram at the connection's current MTU.
        public bool ExceedsMtu => Mtu != 0 && EncryptedBytes + 5 > Mtu;
    }

    internal StateAdmission SendGameState(MsgState message, INetChannel recipient, bool measure)
    {
        if (!_initialized || recipient is not NetChannel { IsConnected: true } channel)
            return default;

        var start = measure ? Stopwatch.GetTimestamp() : 0;
        var packet = BuildStatePacket(message, channel.Connection.Peer, GetMessageId(message),
            channel.Encryption == null ? 0 : NetEncryption.EncryptionOverhead, measure, out var packing);
        var packed = measure ? Stopwatch.GetTimestamp() - start : 0;
        var method = message.DeliveryMethod;
        LogSend(message, method, packet);
        var mtu = measure ? channel.Connection.CurrentMTU : 0;

        // State messages are unordered, including when PVS is synchronous.
        // Hand the packet straight to Lidgren so the caller can observe admission.
        var result = CoreEncryptSendMessage(channel, new EncryptChannelItem
        {
            Message = packet,
            Method = method,
            SequenceChannel = message.SequenceChannel,
            Capacity = packet.Data.Length,
        }, out var size, replaceableState: true);
        return new StateAdmission(result, packed, size, mtu) { Packing = packing };
    }

    // Only the PVS producer knows the compressed size before it needs a transport buffer.
    // Keep ownership of the rented scratch and the unsent packet separate on every failure path.
    internal static NetOutgoingMessage BuildStatePacket(MsgState message, NetPeer peer, byte id,
        int overhead, bool measure, out StatePackTiming timing)
    {
        timing = default;
        var raw = checked((int) message.StateStream.Length);
        // GetGCMemoryInfo allocates. Limit it to measured states large enough to
        // request a 128 KiB scratch bucket. Ordinary deltas only pay for the timers.
        var trackGc = measure && raw >= 64 * 1024;
        if (measure)
            timing.BackgroundBefore = trackGc ? GC.GetGCMemoryInfo(GCKind.Background).Index : -1;
        var pause = measure ? GC.GetTotalPauseDuration() : default;

        NetOutgoingMessage? packet = null;
        byte[]? scratch = null;
        try
        {
            try
            {
                var compressed = 0;
                if (raw > MsgState.CompressionThreshold)
                {
                    var requested = ZStd.CompressBound(raw);
                    var allocated = measure ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    var start = measure ? Stopwatch.GetTimestamp() : 0;
                    scratch = ArrayPool<byte>.Shared.Rent(requested);
                    if (measure)
                    {
                        timing.Rent = Stopwatch.GetTimestamp() - start;
                        timing.RentAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
                        timing.ScratchRequest = requested;
                        timing.ScratchCapacity = scratch.Length;
                    }

                    compressed = message.Compress(scratch);
                }

                var capacity = checked(MsgState.PacketSize(raw, compressed) + overhead);
                var beforeCreate = measure ? GC.GetAllocatedBytesForCurrentThread() : 0;
                var createStart = measure ? Stopwatch.GetTimestamp() : 0;
                packet = peer.CreateMessage(capacity);
                if (measure)
                {
                    timing.Create = Stopwatch.GetTimestamp() - createStart;
                    timing.CreateAllocated = GC.GetAllocatedBytesForCurrentThread() - beforeCreate;
                    timing.PacketRequest = capacity;
                    timing.PacketCapacity = packet.Data.Length;
                }

                var writeStart = measure ? Stopwatch.GetTimestamp() : 0;
                packet.Write(id);
                message.WritePayload(packet, raw, compressed,
                    scratch == null ? message.StateStream.AsSpan() : scratch.AsSpan(0, compressed));
                if (measure)
                    timing.Write = Stopwatch.GetTimestamp() - writeStart;
            }
            finally
            {
                if (scratch != null)
                {
                    var start = measure ? Stopwatch.GetTimestamp() : 0;
                    ArrayPool<byte>.Shared.Return(scratch);
                    if (measure)
                        timing.Return = Stopwatch.GetTimestamp() - start;
                }
            }

            if (measure)
                timing.Pause = GC.GetTotalPauseDuration() - pause;
            if (trackGc)
                timing.BackgroundAfter = GC.GetGCMemoryInfo(GCKind.Background).Index;
            return packet;
        }
        catch
        {
            if (packet != null)
                peer.RecycleUnsentMessage(packet);
            throw;
        }
    }

    private void SetupEncryptionChannel(NetChannel netChannel)
    {
        if (!_config.GetCVar(CVars.NetEncryptionThread))
            return;

        // We create the encryption channel even if the channel isn't encrypted.
        // This is to ensure consistency of behavior between local testing and production scenarios.

        var capacity = Math.Clamp(_config.GetCVar(CVars.NetEncryptionThreadChannelSize), 1, 65536);
        var channel = Channel.CreateBounded<EncryptChannelItem>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        netChannel.EncryptionChannel = channel.Writer;
        var diagnostics = IsServer ? new EncryptionQueueDiagnostics(channel.Reader, capacity) : null;
        netChannel.EncryptionDiagnostics = diagnostics;
        if (diagnostics != null)
            _encryptionQueues.TryAdd(diagnostics, 0);

        netChannel.EncryptionChannelTask = Task.Run(async () =>
        {
            try
            {
                await EncryptionThread(channel.Reader, netChannel);
            }
            finally
            {
                if (diagnostics != null)
                    _encryptionQueues.TryRemove(diagnostics, out _);
            }
        });
    }

    private static void CompleteEncryptionChannel(NetChannel channel)
    {
        if (channel.EncryptionDiagnostics is not { } diagnostics)
        {
            channel.EncryptionChannel?.Complete();
            return;
        }

        lock (diagnostics)
        {
            diagnostics.Closed = true;
            channel.EncryptionChannel!.Complete();
        }
    }

    private async Task EncryptionThread(ChannelReader<EncryptChannelItem> itemChannel, NetChannel netChannel)
    {
        await foreach (var item in itemChannel.ReadAllAsync())
        {
            try
            {
                // Let in-flight ACKs release space without blocking the game thread or
                // letting a new ordered message overtake the old one.
                if (item.Reliable)
                {
                    for (var attempt = 0; attempt < 20 && netChannel.IsConnected &&
                         !netChannel.Connection.CanQueueMessage(item.Method, item.Message.LengthBytes + NetEncryption.EncryptionOverhead); attempt++)
                        await Task.Delay(10).ConfigureAwait(false);
                }
                CoreEncryptSendMessage(netChannel, item, out _);
            }
            catch (Exception e)
            {
                _logger.Error($"Error while encrypting message for send on channel {netChannel}: {e}");
                if (item.Reliable)
                    netChannel.Disconnect("Unable to send reliable game data. Please reconnect.");
            }
            finally
            {
                if (netChannel.EncryptionDiagnostics is { } diagnostics)
                {
                    lock (diagnostics)
                    {
                        diagnostics.Remove(item.DiagnosticType!, item.Capacity);
                        ReleaseEncryptionBudget(netChannel, item.Capacity);
                    }
                }
                else
                {
                    ReleaseEncryptionBudget(netChannel, item.Capacity);
                }
            }
        }
    }

    private void CoreSendMessage(
        NetChannel channel,
        NetMessage message)
    {
        if (!channel.IsConnected)
        {
            _logger.Error(
                $"Tried to send message \"{message}\" to disconnected channel {channel}\n{Environment.StackTrace}");
            return;
        }

        var packet = BuildMessage(message, channel);
        var method = message.DeliveryMethod;
        var seqChannel = message.SequenceChannel;

        LogSend(message, method, packet);

        var item = new EncryptChannelItem
        {
            Message = packet,
            Method = method,
            SequenceChannel = seqChannel,
            Capacity = packet.Data.Length,
        };

        // PVS already runs on workers. Independent messages do not need to
        // change threads twice. Ordered sends always use the same FIFO.
        if (channel.EncryptionChannel is not { } writer ||
            (method is NetDeliveryMethod.Unreliable or NetDeliveryMethod.ReliableUnordered &&
             Environment.CurrentManagedThreadId != _mainThreadId))
        {
            CoreEncryptSendMessage(channel, item, out _);
            return;
        }

        EncryptionRejection rejection = default;
        EncryptionQueueSnapshot? snapshot = null;
        if (channel.EncryptionDiagnostics is { } diagnostics)
        {
            item.DiagnosticType = message is MsgEntity { SystemMessage: { } ev }
                ? ev.GetType()
                : message.GetType();

            lock (diagnostics)
            {
                if (TryQueueEncryption(channel, writer, item, out rejection))
                {
                    diagnostics.Add(item.DiagnosticType, item.Capacity);
                    return;
                }

                if (item.Reliable || diagnostics.ShouldLogUnreliableRejection())
                    snapshot = diagnostics.Snapshot();
            }
        }
        else if (TryQueueEncryption(channel, writer, item, out _))
        {
            return;
        }

        var payloadBytes = packet.LengthBytes;
        channel.Connection.Peer.RecycleUnsentMessage(packet);
        try
        {
            if (snapshot is { } queue)
                LogEncryptionRejection(channel, message.GetType(), item, payloadBytes, rejection, queue);
        }
        finally
        {
            if (item.Reliable)
                channel.Disconnect("Reliable game data queue is full. Please reconnect.");
        }
    }

    private bool TryQueueEncryption(
        NetChannel channel,
        ChannelWriter<EncryptChannelItem> writer,
        EncryptChannelItem item,
        out EncryptionRejection rejection)
    {
        var local = Interlocked.Add(ref channel.PendingEncryptionBytes, item.Capacity);
        var total = Interlocked.Add(ref _encryptionBytes, item.Capacity);
        var limit = EncryptionQueueLimit.None;
        if (local > EncryptionConnectionByteLimit)
            limit |= EncryptionQueueLimit.ConnectionBytes;
        if (total > EncryptionServerByteLimit)
            limit |= EncryptionQueueLimit.ServerBytes;

        if (limit == EncryptionQueueLimit.None)
        {
            if (writer.TryWrite(item))
            {
                rejection = default;
                return true;
            }

            limit = channel.EncryptionDiagnostics?.Closed == true
                ? EncryptionQueueLimit.Closed
                : EncryptionQueueLimit.MessageSlots;
        }

        rejection = new EncryptionRejection(limit, local, total);
        ReleaseEncryptionBudget(channel, item.Capacity);
        return false;
    }

    private void ReleaseEncryptionBudget(NetChannel channel, int capacity)
    {
        Interlocked.Add(ref channel.PendingEncryptionBytes, -capacity);
        Interlocked.Add(ref _encryptionBytes, -capacity);
    }

    private static NetSendResult CoreEncryptSendMessage(
        NetChannel channel, EncryptChannelItem item, out int size, bool replaceableState = false)
    {
        size = 0;
        var connection = channel.Connection;
        if (!channel.IsConnected)
        {
            connection.Peer.RecycleUnsentMessage(item.Message);
            return NetSendResult.FailedNotConnected;
        }
        try
        {
            channel.Encryption?.Encrypt(item.Message);
        }
        catch
        {
            connection.Peer.RecycleUnsentMessage(item.Message);
            throw;
        }

        // SendMessage owns the packet, including on admission failure.
        size = item.Message.LengthBytes;
        var result = connection.Peer.SendMessage(item.Message, connection, item.Method, item.SequenceChannel);
        if (item.Reliable &&
            result is not (NetSendResult.Sent or NetSendResult.Queued or NetSendResult.FailedNotConnected) &&
            (!replaceableState || result is not (NetSendResult.QueueFull or NetSendResult.Dropped)))
            channel.Disconnect($"Reliable game data delivery failed ({result}). Please reconnect.");
        return result;
    }

    private struct EncryptChannelItem
    {
        public required NetOutgoingMessage Message;
        public required NetDeliveryMethod Method;
        public required int SequenceChannel;
        public required int Capacity;
        public Type? DiagnosticType;
        public readonly bool Reliable => Method >= NetDeliveryMethod.ReliableUnordered;
    }
}
