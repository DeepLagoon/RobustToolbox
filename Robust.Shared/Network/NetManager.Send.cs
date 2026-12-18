using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Lidgren.Network;

namespace Robust.Shared.Network;

public sealed partial class NetManager
{
    // Encryption is relatively expensive, so we want to not do it on the main thread.
    // We can't *just* thread pool everything though, because most messages still require strict ordering guarantees.
    // For this reason, we create an "encryption channel" per player and use that to do encryption of ordered messages.

    private long _encryptionBytes;

    internal static bool CanQueueState(INetChannel channel, int previousSize)
    {
        if (channel is not NetChannel real)
            return true;
        // A large initial map must not permanently suppress small subsequent deltas.
        var estimate = Math.Clamp(previousSize, 1024, 1024 * 1024);
        return real.Connection.CanQueueMessage(NetDeliveryMethod.ReliableUnordered, estimate);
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
                CoreEncryptSendMessage(netChannel, item);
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
            CoreEncryptSendMessage(channel, item);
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

    private static void CoreEncryptSendMessage(NetChannel channel, EncryptChannelItem item)
    {
        var connection = channel.Connection;
        if (!channel.IsConnected)
        {
            connection.Peer.RecycleUnsentMessage(item.Message);
            return;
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
        var result = connection.Peer.SendMessage(item.Message, connection, item.Method, item.SequenceChannel);
        if (item.Reliable && result is not (NetSendResult.Sent or NetSendResult.Queued or NetSendResult.FailedNotConnected))
            channel.Disconnect($"Reliable game data delivery failed ({result}). Please reconnect.");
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
