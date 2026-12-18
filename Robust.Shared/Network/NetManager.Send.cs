using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Lidgren.Network;
using Robust.Shared.Network.Messages;

namespace Robust.Shared.Network;

public sealed partial class NetManager
{
    // Encryption is relatively expensive, so we want to not do it on the main thread.
    // We can't *just* thread pool everything though, because most messages still require strict ordering guarantees.
    // For this reason, we create an "encryption channel" per player and use that to do encryption of ordered messages.

    private long _encryptionBytes;

    internal enum StateSendBlock : byte
    {
        None,
        AdmissionBudget,
        ReliableSlots,
    }

    internal static StateSendBlock CheckStateSendCapacity(INetChannel channel, int previousSize)
    {
        if (channel is not NetChannel real)
            return channel.CanSendImmediately(NetDeliveryMethod.ReliableUnordered, 0)
                ? StateSendBlock.None
                : StateSendBlock.ReliableSlots;

        var connection = real.Connection;
        // A large initial map must not permanently suppress small subsequent deltas.
        var overhead = real.Encryption == null ? 0 : NetEncryption.EncryptionOverhead;
        var estimate = Math.Clamp(previousSize, 1024, 1024 * 1024) + overhead;
        if (!connection.CanQueueMessage(NetDeliveryMethod.ReliableUnordered, estimate))
            return StateSendBlock.AdmissionBudget;

        // Socket retries and bytes reserved on the peer are observed separately.
        // One destination's pending datagram must not gate every PVS producer.
        connection.GetSendQueueInfo(NetDeliveryMethod.ReliableUnordered, 0, out _, out var freeWindowSlots);
        return freeWindowSlots > 0 ? StateSendBlock.None : StateSendBlock.ReliableSlots;
    }

    internal readonly record struct StateAdmission(NetSendResult Result, long PackTicks, int EncryptedBytes, int Mtu)
    {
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
        var packet = BuildMessage(message, channel);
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
        return new StateAdmission(result, packed, size, mtu);
    }

    private void SetupEncryptionChannel(NetChannel netChannel)
    {
        if (!_config.GetCVar(CVars.NetEncryptionThread))
            return;

        // We create the encryption channel even if the channel isn't encrypted.
        // This is to ensure consistency of behavior between local testing and production scenarios.

        var channel = Channel.CreateBounded<EncryptChannelItem>(
            new BoundedChannelOptions(Math.Clamp(_config.GetCVar(CVars.NetEncryptionThreadChannelSize), 1, 65536))
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false
            });

        netChannel.EncryptionChannel = channel.Writer;
        netChannel.EncryptionChannelTask = Task.Run(async () =>
        {
            await EncryptionThread(channel.Reader, netChannel);
        });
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
                ReleaseEncryptionBudget(netChannel, item.Capacity);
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

        var local = Interlocked.Add(ref channel.PendingEncryptionBytes, item.Capacity);
        var total = Interlocked.Add(ref _encryptionBytes, item.Capacity);
        if (local <= 32L * 1024 * 1024 && total <= 256L * 1024 * 1024 && writer.TryWrite(item))
            return;

        ReleaseEncryptionBudget(channel, item.Capacity);
        channel.Connection.Peer.RecycleUnsentMessage(packet);
        if (item.Reliable)
            channel.Disconnect("Reliable game data queue is full. Please reconnect.");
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
        public readonly bool Reliable => Method >= NetDeliveryMethod.ReliableUnordered;
    }
}
