using System;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Robust.Server.ServerStatus;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages.Transfer;
using Robust.Shared.Network.Transfer;
using Robust.Shared.Utility;

namespace Robust.Server.Network.Transfer;

[CVarDefs]
internal sealed class ServerTransferImplWebSocket : TransferImplWebSocket
{
    public static readonly CVarDef<string> RelayAddress = CVarDef.Create(
        "transfer.relay_address", "", CVar.SERVERONLY,
        "Canonical IP of the trusted UDP relay serving the same HTTPS transfer path and port. Empty disables routing.");

    private readonly IConfigurationManager _cfg;
    private readonly INetManager _netManager;
    private readonly SemaphoreSlim _apiLock = new(1, 1);
    private readonly TaskCompletionSource _connectTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _stateLock = new();
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(45);

    // To authenticate the client doing the HTTP request,
    // we ask that they provide a key we gave them via Lidgren traffic.
    internal byte[]? Key { get; private set; }

    public ServerTransferImplWebSocket(
        ISawmill sawmill,
        BaseTransferManager parent,
        IConfigurationManager cfg,
        INetManager netManager,
        INetChannel channel)
        : base(sawmill, parent, channel)
    {
        _cfg = cfg;
        _netManager = netManager;
    }

    internal static string GetTransferUrl(string endpoint, string relayAddress, IPAddress peer)
    {
        var uriBuilder = new UriBuilder(string.Concat(
            endpoint.TrimEnd("/"),
            ServerTransferManager.TransferApiUrl));

        // Only the server-observed UDP peer selects the relay. Never redirect a
        // transfer key using a client-provided hostname or a forwarded header.
        if (peer.IsIPv4MappedToIPv6)
            peer = peer.MapToIPv4();

        if (uriBuilder.Scheme == "https" && relayAddress.Length != 0 &&
            peer.ToString().Equals(relayAddress, StringComparison.OrdinalIgnoreCase))
        {
            uriBuilder.Host = relayAddress;
        }

        uriBuilder.Scheme = uriBuilder.Scheme switch
        {
            "http" => "ws",
            "https" => "wss",
            _ => throw new InvalidOperationException($"Invalid API endpoint scheme: {uriBuilder.Scheme}")
        };

        return uriBuilder.ToString();
    }

    public override Task ServerInit() => ServerInit(ConnectTimeout);

    internal async Task ServerInit(TimeSpan timeout)
    {
        var key = RandomNumberGenerator.GetBytes(RandomKeyBytes);
        lock (_stateLock)
            Key = key;

        var url = GetTransferUrl(
            _cfg.GetCVar(CVars.TransferHttpEndpoint),
            _cfg.GetCVar(RelayAddress),
            Channel.RemoteEndPoint.Address);

        Sawmill.Verbose($"Transfer API URL is '{url}'");

        var initMsg = new MsgTransferInit();
        initMsg.HttpInfo = (url, key);

        _netManager.ServerSendMessage(initMsg, Channel);

        try
        {
            await _connectTcs.Task.WaitAsync(timeout);
        }
        catch (TimeoutException)
        {
            // Accept and disconnect run on different threads. Only the winner may close the channel.
            if (CancelHandshake() && Channel.IsConnected)
            {
                Sawmill.Warning($"Transfer WebSocket timed out after {timeout.TotalSeconds}s for {Channel.UserId}");
                Channel.Disconnect("Не удалось открыть WebSocket за 45 секунд. Повторите вход на сервер.");
            }

            // Preserve a racing successful accept or propagate cancellation to NetManager.
            await _connectTcs.Task;
        }
    }

    private bool CancelHandshake()
    {
        lock (_stateLock)
        {
            Key = null;
            return _connectTcs.TrySetCanceled();
        }
    }

    public override Task ClientInit(CancellationToken cancel)
    {
        throw new NotSupportedException();
    }

    public async Task HandleApiRequest(NetUserId userId, IStatusHandlerContext context)
    {
        using var _ = await _apiLock.WaitGuardAsync();

        byte[]? key;
        lock (_stateLock)
            key = Key;

        if (key == null)
        {
            Sawmill.Warning($"HTTP request failed: UserID '{userId}' has no pending handshake");
            await context.RespondErrorAsync(HttpStatusCode.BadRequest);
            return;
        }

        if (!context.RequestHeaders.TryGetValue(KeyHeaderName, out var keyValue) || keyValue is not [{ } keyValueStr])
        {
            await context.RespondErrorAsync(HttpStatusCode.BadRequest);
            return;
        }

        var buf = new byte[RandomKeyBytes];

        if (!Convert.TryFromBase64String(keyValueStr, buf, out var written) || written != RandomKeyBytes)
        {
            Sawmill.Verbose("HTTP request failed: key is not valid base64 or wrong length");
            await context.RespondErrorAsync(HttpStatusCode.BadRequest);
            return;
        }

        if (!CryptographicOperations.FixedTimeEquals(buf, key))
        {
            Sawmill.Warning("HTTP request failed: key is wrong");
            await context.RespondErrorAsync(HttpStatusCode.Unauthorized);
            return;
        }

        Sawmill.Debug("Client connect to transfer WS channel: {UserId}", userId);

        WebSocket socket;
        try
        {
            socket = await context.AcceptWebSocketAsync();
        }
        catch (Exception e) when (e is WebSocketException or HttpListenerException or System.IO.IOException
                                  or OperationCanceledException or ObjectDisposedException)
        {
            if (CancelHandshake() && Channel.IsConnected)
            {
                Sawmill.Warning($"Transfer WebSocket accept failed for {userId}: {e.Message}");
                Channel.Disconnect("Не удалось открыть WebSocket. Повторите вход на сервер.");
            }
            return;
        }

        lock (_stateLock)
        {
            // HttpListener cannot cancel an in-flight upgrade. Never attach a late socket.
            if (Key == null || !Channel.IsConnected)
            {
                socket.Dispose();
                _connectTcs.TrySetCanceled();
                Key = null;
                return;
            }

            WebSocket = socket;
            Key = null;
            _connectTcs.TrySetResult();
        }

        ReadThread();
    }

    public override void Dispose()
    {
        CancelHandshake();
        base.Dispose();
    }
}
