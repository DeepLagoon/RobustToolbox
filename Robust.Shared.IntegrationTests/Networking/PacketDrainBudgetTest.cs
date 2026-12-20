using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Server;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Exceptions;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Profiling;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.UnitTesting.Shared.Networking;

public sealed class PacketDrainBudgetTest : RobustIntegrationTest
{
    [TestCase(true)]
    [TestCase(false)]
    public void OnePeerCannotRestartTheFrameBudgetAndPriorityRotates(bool countLimited)
    {
        var manager = CreateManager(countLimited ? 1 : 16, countLimited ? 1024 : 1);
        var first = AddPeer(manager, 2);
        var second = AddPeer(manager, 2);

        manager.ProcessPackets();
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(1));
        Assert.That(manager.LastPacketDrain.Remaining, Is.EqualTo(3));
        Assert.That(first.IncomingQueueCount, Is.EqualTo(1));
        Assert.That(second.IncomingQueueCount, Is.EqualTo(2));
        Assert.That(countLimited ? manager.LastPacketDrain.CountLimited : manager.LastPacketDrain.BytesLimited,
            Is.EqualTo(2));

        manager.ProcessPackets();
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(1));
        Assert.That(manager.LastPacketDrain.Remaining, Is.EqualTo(2));
        Assert.That(first.IncomingQueueCount, Is.EqualTo(1));
        Assert.That(second.IncomingQueueCount, Is.EqualTo(1));
    }

    [TestCase(4000, 16000, 0.049, 4000)]
    [TestCase(4000, 16000, 0.050, 8000)]
    [TestCase(4000, 16000, 0.100, 16000)]
    [TestCase(4000, 16000, 47.0, 16000)]
    [TestCase(4000, 9000, 47.0, 9000)]
    [TestCase(4000, 0, 47.0, 4000)]
    [TestCase(16000, 16000, 47.0, 16000)]
    [TestCase(50000, 200000, 47.0, 100000)]
    [TestCase(0, 0, 0.0, 100)]
    public void BacklogRecoveryIsBounded(int normal, int maximum, double oldestSeconds, int expected)
    {
        Assert.That(NetManager.DrainBudgetMicros(normal, maximum, oldestSeconds), Is.EqualTo(expected));
    }

    [TestCase(255, 4000)]
    [TestCase(256, 8000)]
    [TestCase(512, 16000)]
    [TestCase(32768, 16000)]
    public void FreshBurstCanUseRecoveryBudget(int queued, int expected)
    {
        Assert.That(NetManager.DrainBudgetMicros(4000, 16000, 0, queued), Is.EqualTo(expected));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ExtraPassesShareFrameLimitsAndResetOnNormalInput(bool countLimited)
    {
        var manager = CreateManager(countLimited ? 3 : 16, countLimited ? 1024 : 15);
        var peer = AddPeer(manager, 1);
        Assert.That(manager.CanDrainBetweenTicks(), Is.False);
        manager.ProcessPackets();
        Assert.That(manager.CanDrainBetweenTicks(), Is.False);
        for (var index = 0; index < 4; index++)
            peer.ReleaseMessage(peer.CreateIncomingMessage(NetIncomingMessageType.DebugMessage, "test"));

        Assert.That(manager.CanDrainBetweenTicks(), Is.True);
        manager.ProcessPackets(betweenTicks: true);
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(2));
        Assert.That(manager.CanDrainBetweenTicks(), Is.False);
        Assert.That(peer.IncomingQueueCount, Is.EqualTo(2));

        manager.ProcessPackets();
        Assert.That(peer.IncomingQueueCount, Is.Zero);
    }

    [Test]
    public void OverrunningHandlerCannotStartAnotherPassUntilNextFrame()
    {
        var manager = CreateManager(4096, 8 * 1024 * 1024, micros: 100);
        var peer = CreateAckPeer(manager, 1, _ => System.Threading.Thread.Sleep(2));
        QueueAck(peer.m_connections[0], 1);
        QueueAck(peer.m_connections[0], 2);
        manager.ProcessPackets();
        Assert.That(peer.IncomingQueueCount, Is.EqualTo(1));
        Assert.That(manager.CanDrainBetweenTicks(), Is.False);
        manager.ProcessPackets(betweenTicks: true);
        Assert.That(peer.IncomingQueueCount, Is.EqualTo(1));
        manager.ProcessPackets();
        Assert.That(peer.IncomingQueueCount, Is.Zero);
    }

    [Test]
    public async Task ServerReadsNewAcksBetweenFiveTicksWithoutRepeatingFrameInput()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        await server.WaitRunTicks(2);
        await server.WaitPost(() =>
        {
            var timing = server.Timing;
            var initial = timing.CurTick;
            var manager = CreateManager(4096, 8 * 1024 * 1024);
            var received = new List<(uint Sequence, uint Tick, bool Simulating, TimeSpan Remainder)>();
            var peer = CreateAckPeer(manager, 1, ack => received.Add((ack.Sequence.Value, timing.CurTick.Value,
                timing.InSimulation, timing.TickRemainder)));
            RunFiveTickFrames(server, manager, 1, true, ticks =>
            {
                if (ticks < 5)
                    QueueAck(peer.m_connections[0], timing.CurTick.Value);
            });
            Assert.That(received, Has.Count.EqualTo(4));
            for (var index = 0u; index < 4; index++)
                Assert.That(received[(int) index], Is.EqualTo((initial.Value + index, initial.Value + index + 1, false, TimeSpan.Zero)));
        });
    }

    [Test, Explicit("Synthetic long round: real server ticks, PVS and local Lidgren queues, no sockets.")]
    public async Task LongRoundCatchUpLoad()
    {
        const int players = 106;
        const int frames = 240;
        const int entities = 1400000;
        const int batchSize = 100000;
        const int burstTick = 200;
        const int secondBurstTick = 600;
        using var server = StartServer(new ServerIntegrationOptions
        {
            Pool = false,
            CVarOverrides =
            {
                ["thread.parallel_count"] = "6",
                ["net.tickrate"] = "30"
            }
        });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(players);
        var avatars = new EntityUid[players];
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            server.Timing.CurTick += 5500000;
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, true);
            map = server.System<SharedMapSystem>().CreateMap();
        });
        for (var start = 0; start < entities; start += batchSize)
        {
            await server.WaitPost(() =>
            {
                for (var index = start; index < start + batchSize; index++)
                {
                    var location = new Vector2(index % 1000, index / 1000);
                    var entity = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, location));
                    if (index >= players)
                        continue;

                    avatars[index] = entity;
                    server.PlayerMan.SetAttachedEntity(sessions[index], entity);
                    server.PlayerMan.JoinGame(sessions[index]);
                }
            });
            await server.WaitRunTicks(2);
        }
        await server.WaitRunTicks(20);
        await server.WaitAssertion(() =>
        {
            var pvs = server.System<PvsSystem>();
            var transform = server.System<SharedTransformSystem>();
            pvs.ProcessDisconnections();
            var capacity = pvs.PlayerData[sessions[0]].DataMemory.CurrentSize;
            Assert.That(capacity, Is.GreaterThanOrEqualTo(entities));
            Assert.That(server.EntMan.EntityCount, Is.GreaterThanOrEqualTo(entities));
            var scenarios = new[]
            {
                (2000, 0, false),
                (8000, 0, false),
                (4000, 16000, false),
                (4000, 16000, true)
            };
            foreach (var (budget, recovery, interleave) in scenarios)
            {
                var manager = CreateManager(4096, 8 * 1024 * 1024, micros: budget, recovery: recovery);
                var outOfOrder = 0;
                var delays = new List<uint>(players * (frames * 10 + 390));
                var previous = new uint[players];
                var peer = CreateAckPeer(manager, players, ack =>
                {
                    var end = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 8 / 1000000;
                    var connection = ack.MsgChannel.RemoteEndPoint.Port - 12000;
                    var sequence = ack.Sequence.Value;
                    if (sequence < previous[connection])
                        outOfOrder++;
                    previous[connection] = sequence;
                    delays.Add(server.Timing.CurTick.Value - sequence);
                    while (Stopwatch.GetTimestamp() < end)
                        System.Threading.Thread.SpinWait(8);
                });
                AddPeer(manager, 0);
                var sent = 0;
                var peak = 0;
                var recoveredAfter = -1;
                var secondRecovery = -1;
                var tailStart = 0;
                var watch = Stopwatch.StartNew();
                RunFiveTickFrames(server, manager, frames, interleave, ticks =>
                {
                    if (ticks > burstTick && ticks <= secondBurstTick && recoveredAfter < 0 && peer.IncomingQueueCount == 0)
                        recoveredAfter = ticks - burstTick;
                    if (ticks > secondBurstTick && secondRecovery < 0 && peer.IncomingQueueCount == 0)
                        secondRecovery = ticks - secondBurstTick;
                    if (ticks == frames * 5 - 200)
                        tailStart = delays.Count;
                    var copies = ticks switch
                    {
                        burstTick => 102,
                        secondBurstTick => 292,
                        _ => 2,
                    };
                    foreach (var connection in peer.m_connections)
                    {
                        for (var copy = 0; copy < copies; copy++)
                            QueueAck(connection, server.Timing.CurTick.Value);
                        sent += copies;
                    }
                    peak = Math.Max(peak, peer.IncomingQueueCount);
                }, ticks =>
                {
                    for (var index = 0; index < players; index++)
                    {
                        var location = new Vector2(index, 20 + 10 * MathF.Sin(ticks * MathF.PI / 100));
                        transform.SetCoordinates(avatars[index], new EntityCoordinates(map, location));
                    }
                });
                pvs.ProcessDisconnections();
                foreach (var session in sessions)
                    Assert.That(pvs.PlayerData[session].LastReceivedAck, Is.EqualTo(server.Timing.CurTick - 1));
                var remaining = peer.IncomingQueueCount;
                var tail = delays.GetRange(tailStart, delays.Count - tailStart);
                tail.Sort();
                delays.Sort();
                var deliveredBeforeFlush = delays.Count;
                var p95 = delays[delays.Count * 95 / 100];
                var maxDelay = delays[^1];
                var extraPasses = 0;
                while (peer.IncomingQueueCount > 0 && extraPasses++ < 512)
                    manager.ProcessPackets();
                watch.Stop();
                TestContext.Out.WriteLine($"LONG_ROUND players={players} entities={server.EntMan.EntityCount} capacity={capacity} " +
                    $"ticks={frames * 5} budget={budget} recovery={recovery} interleave={interleave} sent={sent} " +
                    $"delivered_before_flush={deliveredBeforeFlush} rejected={peer.IncomingQueueRejections} peak={peak} " +
                    $"remaining={remaining} extra_passes={extraPasses} recovery_ticks={recoveredAfter} second_recovery_ticks={secondRecovery} " +
                    $"p95_ticks={p95} max_ticks={maxDelay} p95_tail_ticks={tail[tail.Count * 95 / 100]} wall_ms={watch.ElapsedMilliseconds}");
                Assert.That(outOfOrder, Is.Zero);
                Assert.That(peer.IncomingQueueCount, Is.Zero);
                Assert.That(delays.Count + peer.IncomingQueueRejections, Is.EqualTo(sent));
                if (!interleave)
                    continue;

                Assert.That(peer.IncomingQueueRejections, Is.Zero);
                Assert.That(recoveredAfter, Is.Positive);
                Assert.That(secondRecovery, Is.Positive);
                Assert.That(remaining, Is.LessThan(4096));
            }
        });
    }

    private static void RunFiveTickFrames(ServerIntegrationInstance server, NetManager manager, int frames,
        bool interleave, Action<int> afterTick, Action<int>? beforeTick = null)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var host = server.ResolveDependency<BaseServer>();
        var timing = server.Timing;
        var network = typeof(BaseServer).GetField("_network", flags)!;
        var previous = network.GetValue(host);
        var input = typeof(BaseServer).GetMethod("Input", flags)!.CreateDelegate<Action<FrameEventArgs>>(host);
        var update = typeof(BaseServer).GetMethod("Update", flags)!.CreateDelegate<Action<FrameEventArgs>>(host);
        var loop = new GameLoop(timing, new RuntimeLog(), new ProfManager(), new LogManager().RootSawmill,
            new GameLoopOptions(false));
        var inputs = 0;
        var ticks = 0;
        var restored = true;
        loop.Input += (_, args) =>
        {
            inputs++;
            input(args);
            if (!interleave)
                manager.ProcessPackets();
        };
        loop.Tick += (_, args) =>
        {
            var remainder = timing.TickRemainder;
            beforeTick?.Invoke(ticks);
            update(args);
            restored &= timing.InSimulation && timing.TickRemainder == remainder;
            afterTick(++ticks);
        };
        loop.Render += (_, _) =>
        {
            loop.Running = inputs < frames;
            timing.LastTick = timing.RealTime - timing.TickPeriod * 6;
        };
        var paused = timing.Paused;
        var simulating = timing.InSimulation;
        var lastTick = timing.LastTick;
        try
        {
            if (interleave)
                network.SetValue(host, manager);
            timing.Paused = false;
            timing.InSimulation = false;
            timing.LastTick = timing.RealTime - timing.TickPeriod * 6;
            loop.Run();
        }
        finally
        {
            network.SetValue(host, previous);
            timing.InSimulation = simulating;
            timing.Paused = paused;
            timing.LastTick = lastTick;
        }

        Assert.That(inputs, Is.EqualTo(frames));
        Assert.That(ticks, Is.EqualTo(frames * 5));
        Assert.That(restored, Is.True);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void IdleSocketDoesNotReservePartOfTheBudget(bool busyFirst)
    {
        var manager = CreateManager(4, 1024);
        var first = AddPeer(manager, busyFirst ? 7 : 0);
        var second = AddPeer(manager, busyFirst ? 0 : 7);
        var busy = busyFirst ? first : second;

        manager.ProcessPackets();
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(4));
        Assert.That(manager.LastPacketDrain.Remaining, Is.EqualTo(3));
        Assert.That(busy.IncomingQueueCount, Is.EqualTo(3));

        manager.ProcessPackets();
        Assert.That(busy.IncomingQueueCount, Is.Zero);
    }

    [Test]
    public void RotateBetweenBusySocketsEvenAcrossIdleListeners()
    {
        var manager = CreateManager(1, 1024);
        var first = AddPeer(manager, 8);
        var second = AddPeer(manager, 8);
        AddPeer(manager, 0);
        AddPeer(manager, 0);

        for (var frame = 1; frame <= 8; frame++)
        {
            manager.ProcessPackets();
            Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(1));
            Assert.That(first.IncomingQueueCount, Is.EqualTo(8 - (frame + 1) / 2));
            Assert.That(second.IncomingQueueCount, Is.EqualTo(8 - frame / 2));
        }
    }

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public void BusySocketUsesTheUnusedShareWithoutRestartingTheBudget(bool busyFirst, bool limitCount)
    {
        // AddPeer writes a one-byte length followed by four ASCII bytes.
        var manager = CreateManager(limitCount ? 4 : 20, limitCount ? 1024 : 20);
        var first = AddPeer(manager, busyFirst ? 10 : 1);
        var second = AddPeer(manager, busyFirst ? 1 : 10);
        manager.ProcessPackets();
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(4));
        Assert.That(manager.LastPacketDrain.PayloadBytes, Is.EqualTo(20));
        Assert.That(manager.LastPacketDrain.Remaining, Is.EqualTo(7));
        Assert.That((busyFirst ? first : second).IncomingQueueCount, Is.EqualTo(7));
        Assert.That((busyFirst ? second : first).IncomingQueueCount, Is.Zero);
        Assert.That(manager.CanDrainBetweenTicks(), Is.False);
    }

    [Test]
    public void BothActiveSocketsGetTheirShare()
    {
        var manager = CreateManager(4, 1024);
        var first = AddPeer(manager, 10);
        var second = AddPeer(manager, 10);

        manager.ProcessPackets();
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(4));
        Assert.That(first.IncomingQueueCount, Is.EqualTo(8));
        Assert.That(second.IncomingQueueCount, Is.EqualTo(8));
    }

    [Test]
    public void ClientDoesNotUseServerLimits()
    {
        var manager = CreateManager(1, 1, server: false);
        var peer = AddPeer(manager, 8);

        manager.ProcessPackets();
        Assert.That(peer.IncomingQueueCount, Is.Zero);
    }

    private static NetPeer AddPeer(NetManager manager, int messages)
    {
        var peers = (IList) typeof(NetManager).GetField("_netPeers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var type = typeof(NetManager).GetNestedType("NetPeerData", BindingFlags.NonPublic)!;
        var peer = new NetPeer(new NetPeerConfiguration("packet-drain"));
        peers.Add(Activator.CreateInstance(type, peer));
        for (var index = 0; index < messages; index++)
            peer.ReleaseMessage(peer.CreateIncomingMessage(NetIncomingMessageType.DebugMessage, "test"));
        return peer;
    }

    private static NetPeer CreateAckPeer(NetManager manager, int players, ProcessMessage<MsgStateAck> callback)
    {
        manager.RegisterNetMessage(callback);
        var peer = AddPeer(manager, 0);
        typeof(NetPeer).GetField("m_status", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(peer, NetPeerStatus.Running);
        var type = typeof(NetManager).GetNestedType("NetChannel", BindingFlags.NonPublic)!;
        var channels = (IDictionary) typeof(NetManager).GetField("_channels", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        for (var index = 0; index < players; index++)
        {
            var connection = new NetConnection(peer, new IPEndPoint(IPAddress.Loopback, 12000 + index))
            {
                m_status = NetConnectionStatus.Connected,
                m_visibleStatus = NetConnectionStatus.Connected,
            };
            var user = new NetUserData(new NetUserId(Guid.NewGuid()), $"player{index}");
            var channel = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic,
                null, [manager, connection, user, LoginType.Guest], null)!;
            type.GetProperty("IsHandshakeComplete")!.SetValue(channel, true);
            channels.Add(connection, channel);
            peer.m_connections.Add(connection);
        }
        return peer;
    }

    private static void QueueAck(NetConnection connection, uint tick)
    {
        var message = connection.Peer.CreateIncomingMessage(NetIncomingMessageType.Data, 5);
        message.m_senderConnection = connection;
        message.m_receiveTime = NetTime.Now;
        message.Write((byte) 1);
        message.Write(tick);
        connection.Peer.ReleaseMessage(message);
    }

    private static NetManager CreateManager(int messages, int bytes, bool server = true, int micros = 100000, int recovery = 0)
    {
        var manager = new NetManager();
        typeof(NetManager).GetProperty(nameof(NetManager.IsServer))!.SetValue(manager, server);
        var config = new Mock<IConfigurationManagerInternal>();
        config.Setup(configManager => configManager.GetCVar(CVars.NetDrainMessages)).Returns(messages);
        config.Setup(configManager => configManager.GetCVar(CVars.NetDrainBytes)).Returns(bytes);
        config.Setup(configManager => configManager.GetCVar(CVars.NetDrainMicros)).Returns(micros);
        config.Setup(configManager => configManager.GetCVar(CVars.NetDrainCatchUpMicros)).Returns(recovery);
        SetField("_config", config.Object);
        SetField("_logger", Mock.Of<ISawmill>());
        SetField("_loggerPacket", new LogManager().RootSawmill);
        SetField("_prof", new ProfManager());
        return manager;

        void SetField(string name, object value)
        {
            typeof(NetManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, value);
        }
    }
}
