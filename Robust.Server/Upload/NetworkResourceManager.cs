using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Robust.Server.Console;
using Robust.Server.Player;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.IoC;
using Robust.Shared.Network;
using Robust.Shared.Network.Transfer;
using Robust.Shared.Player;
using Robust.Shared.Upload;
using Robust.Shared.Utility;
using Robust.Shared.ViewVariables;

namespace Robust.Server.Upload;

public sealed class NetworkResourcesUploadedEvent
{
    public ICommonSession Session { get; }
    public ImmutableArray<(ResPath Relative, byte[] Data)> Files { get; }

    internal NetworkResourcesUploadedEvent(ICommonSession session, ImmutableArray<(ResPath, byte[])> files)
    {
        Session = session;
        Files = files;
    }
}

public sealed partial class NetworkResourceManager : SharedNetworkResourceManager
{
    internal const int AckInitial = 1;

    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IServerNetManager _serverNetManager = default!;
    [Dependency] private IConfigurationManager _cfgManager = default!;
    [Dependency] private IConGroupController _controller = default!;

    [Obsolete("Use ResourcesUploaded instead")]
    public event Action<ICommonSession, NetworkResourceUploadMessage>? OnResourceUploaded;
    public event Action<NetworkResourcesUploadedEvent>? ResourcesUploaded;

    [ViewVariables] public bool Enabled { get; private set; } = true;
    [ViewVariables] public float SizeLimit { get; private set; }

    internal event Action<INetChannel, int>? AckReceived;

    internal override void Initialize()
    {
        base.Initialize();

        TransferManager.RegisterTransferMessage(TransferKeyNetworkDownload);
        TransferManager.RegisterTransferMessage(TransferKeyNetworkUpload, ReceiveUpload);

        _cfgManager.OnValueChanged(CVars.ResourceUploadingEnabled, value => Enabled = value, true);
        _cfgManager.OnValueChanged(CVars.ResourceUploadingLimitMb, value => SizeLimit = value, true);

        _serverNetManager.RegisterNetMessage<NetworkResourceAckMessage>(RxAck);
    }

    private void RxAck(NetworkResourceAckMessage message)
    {
        AckReceived?.Invoke(message.MsgChannel, message.Key);
    }

    private async void ReceiveUpload(TransferReceivedEvent transfer)
    {
        // Do not allow uploading any new resources if it has been disabled.
        // Note: Any resources uploaded before being disabled will still be kept and sent.
        if (!Enabled)
        {
            transfer.Channel.Disconnect("Resource upload not enabled.");
            return;
        }

        if (!_playerManager.TryGetSessionByChannel(transfer.Channel, out var session))
        {
            transfer.Channel.Disconnect("Not in-game");
            return;
        }

        if (!_controller.CanCommand(session, "uploadfile"))
        {
            transfer.Channel.Disconnect("Not authorized");
            return;
        }

        Sawmill.Verbose("Ingesting file uploads from {Session}", session);

        List<(ResPath Relative, byte[] Data)> ingested;
        try
        {
            await using var stream = transfer.DataStream;
            // Keep YAML scanning off the simulation thread even for buffered maps.
            ingested = await Task.Run(() => IngestFileStream(stream));
        }
        catch (Exception e)
        {
            Sawmill.Warning($"Resource upload interrupted for {transfer.Channel.UserId}: {e.Message}");
            return;
        }

        Sawmill.Verbose("Ingesting file uploads complete, distributing...");

        // Keep all uploads in /Uploaded and the audit events below. Clients receive
        // spawned maps as entity states and do not need the source YAML.
        var clientFiles = ingested.Where(f => IsClientResource(f.Data)).ToList();
        if (clientFiles.Count != 0)
        {
            foreach (var channel in _serverNetManager.Channels)
            {
                // Joining players receive the full snapshot from SendToNewUser after handshake.
                if (channel.IsConnected && channel.IsHandshakeComplete)
                    SendToPlayer(channel, clientFiles);
            }
        }

#pragma warning disable CS0618 // Type or member is obsolete
        if (OnResourceUploaded != null)
        {
            foreach (var (relative, data) in ingested)
            {
                OnResourceUploaded?.Invoke(session, new NetworkResourceUploadMessage
                {
                    MsgChannel = session.Channel,
                    Data = data,
                    RelativePath = relative
                });
            }
        }
#pragma warning restore CS0618 // Type or member is obsolete

        ResourcesUploaded?.Invoke(new NetworkResourcesUploadedEvent(session, [.. ingested]));
    }

    protected override void ValidateUpload(uint size)
    {
        if (SizeLimit > 0f && size * BytesToMegabytes > SizeLimit)
            throw new Exception("File upload too large!");
    }

    internal override bool IsClientResource(byte[] data) => !UploadedMap.IsMap(data);

    internal bool SendToNewUser(INetChannel channel)
    {
        var clientFiles = ClientResources().ToList();
        if (clientFiles.Count == 0)
            return false;

        SendToPlayer(channel, clientFiles, AckInitial);
        return true;
    }

    private async void SendToPlayer(INetChannel channel, List<(ResPath Relative, byte[] Data)> files, int ack = 0)
    {
        try
        {
            await SendFiles(channel, files, ack);
        }
        catch (Exception e)
        {
            if (!channel.IsConnected)
            {
                Sawmill.Debug($"Resource transfer cancelled for {channel.UserId}");
                return;
            }

            Sawmill.Warning($"Resource transfer failed for {channel.UserId} (ack={ack}): {e.Message}");
            // An initial transfer that failed can never be acknowledged.
            if (ack == AckInitial)
                channel.Disconnect("Не удалось передать ресурсы. Повторите вход на сервер.");
        }
    }

    private async Task SendFiles(INetChannel channel, List<(ResPath Relative, byte[] Data)> files, int ack)
    {
        await using var stream = TransferManager.StartTransfer(channel,
            new TransferStartInfo
            {
                MessageKey = TransferKeyNetworkDownload
            });

        var ackBytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(ackBytes, ack);
        await stream.WriteAsync(ackBytes);

        await WriteFileStream(stream, files);
    }
}
