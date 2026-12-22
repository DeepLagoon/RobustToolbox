using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Server.Console;
using Robust.Server.Player;
using Robust.Shared.Console;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;

namespace Robust.UnitTesting.Shared.Networking;

[TestFixture]
internal sealed class RemoteConsoleTest : RobustIntegrationTest
{
    [Test]
    public void CommandLengthBoundary()
    {
        var message = new MsgConCmd { Text = new string('я', MsgConCmd.MaxCommandLength) };
        Assert.That(message.OverLimit, Is.False);
        message.Text += "a";
        Assert.That(message.OverLimit, Is.True);
    }

    [Test]
    public async Task OnlyIncomingCommandsRunPolicy()
    {
        var server = StartServer();
        var client = StartClient();
        await Task.WhenAll(server.WaitIdleAsync(), client.WaitIdleAsync());
        var policy = new Mock<IConGroupControllerImplementation>();
        policy.Setup(p => p.CanCommand(It.IsAny<ICommonSession>(), "guardtest")).Returns(true);
        policy.Setup(p => p.AllowRemoteCommand(It.IsAny<ICommonSession>(), "guardtest allowed")).Returns(true);
        const string privateInput = "guardtest private-text";
        policy.Setup(p => p.GetCompletionWarningCode(privateInput)).Returns("repeated_explain");
        var logs = new LogCatcher();
        var executed = new List<string>();
        var completions = 0;
        await server.WaitPost(() =>
        {
            server.ResolveDependency<IConGroupController>().Implementation = policy.Object;
            server.ResolveDependency<ILogManager>().GetSawmill("con").AddHandler(logs);
            server.ConsoleHost.RegisterCommand("guardtest", "", "", (_, text, _) => executed.Add(text), (_, _) =>
            {
                completions++;
                return CompletionResult.Empty;
            });
        });

        var net = client.ResolveDependency<IClientNetManager>();
        client.SetConnectTarget(server);
        await client.WaitPost(() => net.ClientConnect(null!, 0, null!));
        for (var i = 0; i < 10; i++)
        {
            await server.WaitRunTicks(1);
            await client.WaitRunTicks(1);
        }

        await client.WaitPost(() =>
        {
            net.ClientSendMessage(new MsgConCmd { Text = "guardtest allowed" });
            net.ClientSendMessage(new MsgConCmd { Text = "guardtest denied" });
            net.ClientSendMessage(new MsgConCompletion { Seq = 1, Args = ["guardtest", ""], ArgString = "guardtest " });
            net.ClientSendMessage(new MsgConCompletion
            {
                Seq = 2,
                Args = ["guardtest", ""],
                ArgString = new string('a', MsgConCmd.MaxCommandLength + 1),
            });
            for (var seq = 3; seq <= 4; seq++)
            {
                net.ClientSendMessage(new MsgConCompletion
                {
                    Seq = seq,
                    Args = ["guardtest", "private-text"],
                    ArgString = privateInput,
                });
            }
        });
        await server.WaitRunTicks(2);
        await server.WaitAssertion(() =>
        {
            var session = server.ResolveDependency<IPlayerManager>().Sessions.Single();
            server.ConsoleHost.ExecuteCommand(session, "guardtest internal");
            server.ConsoleHost.ExecuteCommand("guardtest local");
            Assert.That(executed, Is.EqualTo(new[] { "guardtest allowed", "guardtest internal", "guardtest local" }));
            Assert.That(completions, Is.EqualTo(3));
            policy.Verify(p => p.AllowRemoteCommand(session, It.IsAny<string>()), Times.Exactly(2));
            policy.Verify(p => p.AllowRemoteCommand(session, "guardtest denied"), Times.Once);
            policy.Verify(p => p.GetCompletionWarningCode(privateInput), Times.Exactly(2));

            var warnings = logs.CaughtLogs.Where(l => l.Level == Serilog.Events.LogEventLevel.Warning)
                .Select(l => l.RenderMessage()).ToArray();
            Assert.That(warnings, Has.Length.EqualTo(2));
            Assert.That(warnings[0], Does.Contain("size_limit"));
            Assert.That(warnings[1], Does.Contain("repeated_explain"));
            foreach (var warning in warnings)
            {
                Assert.That(warning, Does.Contain("MsgConCompletion").And.Contain(session.Name)
                    .And.Contain(session.UserId.ToString()).And.Not.Contain("private-text"));
            }
        });
    }

    private static MsgConCompletion ReadCompletion(int count, string line, params string[] args)
    {
        var peer = new NetPeer(new NetPeerConfiguration("console-limits"));
        var data = peer.CreateIncomingMessage(NetIncomingMessageType.Data, 64);
        data.Write(42);
        data.WriteVariableInt32(count);
        foreach (var arg in args)
            data.Write(arg);
        data.Write(line);
        var request = new MsgConCompletion();
        request.ReadFromBuffer(data, null!);
        Assert.That(request.Seq, Is.EqualTo(42));
        return request;
    }

    [Test]
    public void CompletionChecksRawAndSplitInputIndependently()
    {
        var limit = new string('я', MsgConCmd.MaxCommandLength);
        var valid = ReadCompletion(1, limit, limit);
        Assert.That(valid.OverLimit, Is.False);
        Assert.That(valid.ArgString, Is.EqualTo(limit));
        Assert.That(valid.Args, Is.EqualTo(new[] { limit }));
        Assert.That(ReadCompletion(1, limit + "a", "a").OverLimit, Is.True);
        Assert.That(ReadCompletion(2, "a", limit, "a").OverLimit, Is.True);
    }

    [Test]
    public void CompletionBoundsArgumentCountBeforeAllocation()
    {
        var args = Enumerable.Repeat("a", MsgConCompletion.MaxArguments).ToArray();
        Assert.That(ReadCompletion(args.Length, "a", args).OverLimit, Is.False);
        foreach (var count in new[] { -1, args.Length + 1, int.MaxValue })
        {
            var rejected = ReadCompletion(count, "a");
            Assert.That(rejected.OverLimit, Is.True);
            Assert.That(rejected.Args, Is.Empty);
        }
    }
}
