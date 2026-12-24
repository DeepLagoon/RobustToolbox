using System;
using System.Collections.Generic;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Primitives;
using Moq;
using NUnit.Framework;
using Robust.Server.Network.Transfer;
using Robust.Server.ServerStatus;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Transfer;

namespace Robust.UnitTesting.Server;

[TestFixture]
public sealed class TransferHandshakeTest
{
    private Mock<INetChannel> _channel = default!;
    private ServerTransferImplWebSocket _transfer = default!;

    [SetUp]
    public void SetUp()
    {
        _channel = new Mock<INetChannel>();
        _channel.SetupGet(c => c.IsConnected).Returns(true);
        _channel.SetupGet(c => c.RemoteEndPoint).Returns(new IPEndPoint(IPAddress.Loopback, 1212));
        var cfg = new Mock<IConfigurationManager>();
        cfg.Setup(c => c.GetCVar(CVars.TransferHttpEndpoint)).Returns("https://example.org/");
        cfg.Setup(c => c.GetCVar(ServerTransferImplWebSocket.RelayAddress)).Returns("");
        _transfer = new ServerTransferImplWebSocket(Mock.Of<ISawmill>(), null!, cfg.Object,
            Mock.Of<INetManager>(), _channel.Object);
    }

    [TearDown]
    public void TearDown() => _transfer.Dispose();

    private Mock<IStatusHandlerContext> Request()
    {
        var request = new Mock<IStatusHandlerContext>();
        request.SetupGet(r => r.RequestHeaders).Returns(new Dictionary<string, StringValues>
        {
            [TransferImplWebSocket.KeyHeaderName] = Convert.ToBase64String(_transfer.Key!)
        });
        return request;
    }

    [Test]
    public void TimeoutCancelsHandshakeAndExplainsRetry()
    {
        Assert.That(ServerTransferImplWebSocket.ConnectTimeout, Is.EqualTo(TimeSpan.FromSeconds(45)));
        Assert.ThrowsAsync<TaskCanceledException>(() => _transfer.ServerInit(TimeSpan.Zero));
        Assert.That(_transfer.Key, Is.Null);
        _channel.Verify(c => c.Disconnect(It.Is<string>(s => s.Contains("45") && s.Contains("Повторите"))), Times.Once);
    }

    [Test]
    public async Task LateAcceptIsDisposedWithoutDisconnectingAgain()
    {
        var handshake = _transfer.ServerInit();
        var request = Request();
        var accept = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);
        request.Setup(r => r.AcceptWebSocketAsync()).Returns(accept.Task);
        var handling = _transfer.HandleApiRequest(default, request.Object);
        request.Verify(r => r.AcceptWebSocketAsync(), Times.Once);
        _transfer.Dispose();
        var socket = new Mock<WebSocket>();
        accept.SetResult(socket.Object);
        await handling;
        Assert.ThrowsAsync<TaskCanceledException>(() => handshake);
        Assert.That(_transfer.WebSocket, Is.Null);
        socket.Verify(s => s.Dispose(), Times.Once);
        _channel.Verify(c => c.Disconnect(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task FailedUpgradeCancelsWaitImmediately()
    {
        var handshake = _transfer.ServerInit();
        var request = Request();
        request.Setup(r => r.AcceptWebSocketAsync()).ThrowsAsync(new WebSocketException());
        await _transfer.HandleApiRequest(default, request.Object);
        Assert.ThrowsAsync<TaskCanceledException>(() => handshake.WaitAsync(TimeSpan.FromSeconds(2)));
        _channel.Verify(c => c.Disconnect(It.IsAny<string>()), Times.Once);
    }

    [Test]
    public async Task SuccessConsumesKeyOnceAndNormalDisposalDoesNotKick()
    {
        var handshake = _transfer.ServerInit();
        var request = Request();
        var socket = new Mock<WebSocket>();
        var read = new TaskCompletionSource<ValueWebSocketReceiveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        socket.Setup(s => s.ReceiveAsync(It.IsAny<Memory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((Memory<byte> _, CancellationToken token) =>
            {
                token.Register(() => read.TrySetCanceled(token));
                return new ValueTask<ValueWebSocketReceiveResult>(read.Task);
            });
        request.Setup(r => r.AcceptWebSocketAsync()).ReturnsAsync(socket.Object);
        await _transfer.HandleApiRequest(default, request.Object);
        await handshake.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.That(_transfer.Key, Is.Null);
        await _transfer.HandleApiRequest(default, request.Object);
        request.Verify(r => r.AcceptWebSocketAsync(), Times.Once);
        request.Verify(r => r.RespondErrorAsync(HttpStatusCode.BadRequest), Times.Once);
        _transfer.Dispose();
        _transfer.Dispose();
        Assert.That(read.Task.IsCanceled, Is.True);
        socket.Verify(s => s.Dispose(), Times.Once);
        _channel.Verify(c => c.Disconnect(It.IsAny<string>()), Times.Never);
    }
}
