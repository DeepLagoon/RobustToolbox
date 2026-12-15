using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Moq;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using RobustIntegrationTest = Robust.UnitTesting.RobustIntegrationTest;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.IntegrationTests.GameObjects;

[NonParallelizable]
public sealed class EntityNetProfileTest : RobustIntegrationTest
{
    private const int Warmup = 3072;
    private const int Ticks = 4096;
    private const int FutureTicks = 31;
    private const int Seed = 23604;

    [Test, Explicit("Run a fresh Release process for each pass.")]
    public async Task Profile()
    {
        var mode = int.Parse(Environment.GetEnvironmentVariable("ENTITYNET_MODE") ?? "0");
        var output = Environment.GetEnvironmentVariable("ENTITYNET_OUTPUT")!;
        await using var writer = File.CreateText(output);
        foreach (var scene in Enum.GetValues<Scene>())
        {
            var options = new ServerIntegrationOptions { Pool = false };
            options.CVarOverrides[CVars.NetTickrate.Name] = "30";
            options.CVarOverrides[CVars.TargetMinimumTickrate.Name] = "30";
            options.CVarOverrides[CVars.ThreadParallelCount.Name] = "1";
            options.CVarOverrides[CVars.PerformanceLogLevel.Name] = "0";
            options.CVarOverrides["log.tick_timing"] = "true";
            var server = StartServer(options);
            await server.WaitIdleAsync();

            var scenario = new Scenario(scene);
            await server.WaitPost(() => scenario.Attach(server, mode));
            await server.WaitRunTicks(Warmup);
            await server.WaitPost(scenario.StartMeasurement);
            await server.WaitRunTicks(Ticks);
            await server.WaitPost(scenario.EndMeasurement);
            await server.WaitRunTicks(FutureTicks);
            await server.WaitPost(scenario.Verify);
            await writer.WriteLineAsync(JsonSerializer.Serialize(scenario.Result(mode)));
            server.Stop();
            await server.WaitIdleAsync();
        }
    }

    private sealed class Scenario(Scene scene)
    {
        private readonly Random _random = new(Seed);
        private readonly List<ProbeEvent> _received = new(256);
        private readonly List<ProbeEvent>[] _due = Enumerable.Range(0, Warmup + Ticks + FutureTicks)
            .Select(_ => new List<ProbeEvent>()).ToArray();
        private readonly List<TickSample> _samples = new(Ticks);
        private INetChannel _channel = default!;
        private IClientNetManager _net = default!;
        private IGameTiming _timing = default!;
        private int _workers;
        private int _tick = -1;
        private uint _sequence;
        private ulong _hash = 14695981039346656037;
        private int _pending;
        private long _tickStart, _entityNet, _ingress, _gcPauseStart;
        private long _allocationStart, _workingSetStart, _warmupStart, _measurementStart;
        private double _warmupMs;
        private TimeSpan _cpuStart;
        private object _measurement = default!;
        private string? _firstDifference;

        public void Attach(ServerIntegrationInstance server, int mode)
        {
            var config = server.ResolveDependency<IConfigurationManager>();
            if (config.IsCVarRegistered("log.entitynet"))
                config.SetCVar("log.entitynet", mode);
            else
                Assert.That(mode, Is.Zero, "A stock build can only run with diagnostics off.");

            _timing = server.Timing;
            _workers = server.ResolveDependency<IParallelManager>().ParallelProcessCount;
            Assert.That(_timing.TickRate, Is.EqualTo(30));
            Assert.That(_workers, Is.EqualTo(1));
            _net = (IClientNetManager) server.NetMan;
            var id = new NetUserId(new Guid(Seed, 0, 0, new byte[8]));
            var channel = new Mock<INetChannel>();
            channel.SetupGet(c => c.UserId).Returns(id);
            channel.SetupGet(c => c.UserName).Returns("Synthetic");
            channel.SetupGet(c => c.IsConnected).Returns(true);
            _channel = channel.Object;
            var session = server.PlayerMan.CreateAndAddSession(_channel);
            server.PlayerMan.SetStatus(session, SessionStatus.Connected);

            var manager = (ServerEntityManager) server.EntMan;
            manager.System<ProfileHandlers>().Scenario = this;
            ((EntitySystemManager) manager.EntitySysManager).UpdateTiming += (name, time) =>
            {
                if (name == "engine.EntityNet")
                    _entityNet = time;
            };

            var loop = (IGameLoop) typeof(BaseServer).GetField("_mainLoop",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(server.ResolveDependency<BaseServer>())!;
            loop.Input += (_, _) => Input();
            loop.Tick += (_, _) => CompleteTick();
            _warmupStart = Stopwatch.GetTimestamp();
        }

        public void StartMeasurement()
        {
            using var process = Process.GetCurrentProcess();
            _measurementStart = Stopwatch.GetTimestamp();
            _warmupMs = Stopwatch.GetElapsedTime(_warmupStart, _measurementStart).TotalMilliseconds;
            _allocationStart = GC.GetTotalAllocatedBytes(true);
            _workingSetStart = process.WorkingSet64;
            _cpuStart = process.TotalProcessorTime;
        }

        public void EndMeasurement()
        {
            using var process = Process.GetCurrentProcess();
            _measurement = new
            {
                wallMs = Stopwatch.GetElapsedTime(_measurementStart).TotalMilliseconds,
                cpuMs = (process.TotalProcessorTime - _cpuStart).TotalMilliseconds,
                allocatedBytes = GC.GetTotalAllocatedBytes(true) - _allocationStart,
                workingSetStart = _workingSetStart,
                workingSetEnd = process.WorkingSet64,
                managedBytesEnd = GC.GetTotalMemory(false),
            };
        }

        private void Input()
        {
            _tick++;
            _entityNet = 0;
            _received.Clear();
            var count = _tick >= Warmup + Ticks ? 0 : scene switch
            {
                Scene.Empty => 1,
                Scene.Cheap => 128,
                Scene.Future => 12,
                Scene.Blocking => _tick % 512 == 127 ? 3 : 1,
                _ => throw new ArgumentOutOfRangeException(),
            };
            // Fixtures and the expected order are prepared outside the ingress and tick clocks.
            Span<int> slots = stackalloc int[count];
            var batch = new MsgEntity[count];
            for (var i = 0; i < count; i++)
            {
                var ahead = scene == Scene.Future ? _random.Next(1, FutureTicks + 1) : 0;
                var block = scene == Scene.Blocking && count == 3 && i == 1
                    ? (_tick / 512 % 4) switch { 0 => 15, 1 => 55, 2 => 110, _ => 255 }
                    : 0;
                var evt = new ProbeEvent(++_sequence, block, scene is Scene.Cheap or Scene.Future ? 16 : 0);
                slots[i] = _tick + ahead;
                _due[slots[i]].Add(evt);
                batch[i] = new MsgEntity
                {
                    MsgChannel = _channel,
                    SourceTick = _timing.CurTick + (uint) ahead,
                    Sequence = evt.Sequence,
                    Type = EntityMessageType.SystemMessage,
                    SystemMessage = evt,
                };
            }

            _pending += count;
            _gcPauseStart = GC.GetTotalPauseDuration().Ticks;
            var ingressStart = Stopwatch.GetTimestamp();
            // Reverse sequence order at ingress to exercise the priority queue even for ready batches.
            for (var i = batch.Length - 1; i >= 0; i--)
            {
                ((ProbeEvent) batch[i].SystemMessage).Arrival = Stopwatch.GetTimestamp();
                _net.DispatchLocalNetMessage(batch[i]);
            }
            _tickStart = Stopwatch.GetTimestamp();
            _ingress = _tickStart - ingressStart;
        }

        private void CompleteTick()
        {
            var elapsed = Stopwatch.GetTimestamp() - _tickStart;
            var pause = GC.GetTotalPauseDuration().Ticks - _gcPauseStart;
            var expected = _due[_tick];
            if (_firstDifference == null && !expected.SequenceEqual(_received))
            {
                var mismatch = Enumerable.Range(0, Math.Min(expected.Count, _received.Count))
                    .FirstOrDefault(i => !ReferenceEquals(expected[i], _received[i]), -1);
                _firstDifference = $"seed={Seed}, tick={_tick}, index={mismatch}, " +
                    $"expectedCount={expected.Count}, actualCount={_received.Count}";
                if (mismatch >= 0)
                    _firstDifference += $", expectedSequence={expected[mismatch].Sequence}, " +
                        $"actualSequence={_received[mismatch].Sequence}";
            }

            _pending -= _received.Count;
            long maxLatency = 0, totalLatency = 0;
            foreach (var evt in _received)
            {
                if (!evt.OrdinarySeen)
                    _firstDifference ??= $"seed={Seed}, tick={_tick}, missing ordinary event: {evt.Sequence}";
                var latency = evt.Completed - evt.Arrival;
                maxLatency = Math.Max(maxLatency, latency);
                totalLatency += latency;
                _hash = (_hash ^ evt.Sequence) * 1099511628211;
                _hash = (_hash ^ (uint) _tick) * 1099511628211;
                _hash = (_hash ^ evt.WorkResult) * 1099511628211;
            }

            if (_tick >= Warmup && _tick < Warmup + Ticks)
                _samples.Add(new TickSample(elapsed, _entityNet, _ingress, pause, totalLatency,
                    maxLatency, expected.Count, _pending));
            expected.Clear();
        }

        public void Verify()
        {
            Assert.That(_firstDifference, Is.Null);
            Assert.That(_pending, Is.Zero);
            Assert.That(_samples, Has.Count.EqualTo(Ticks));
        }

        public object Result(int mode) => new
        {
            mode, scene = scene.ToString(), seed = Seed, tickRate = 30, workers = _workers,
            warmupTicks = Warmup, measuredTicks = Ticks, drainTicks = FutureTicks,
            warmupMs = _warmupMs,
            timestampHz = Stopwatch.Frequency, serverGc = System.Runtime.GCSettings.IsServerGC,
            runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            receivedFingerprint = _hash.ToString("x16"), totalEvents = _sequence, measurement = _measurement,
            tickFields = new[] { "wall", "entityNet", "ingress", "pause100ns", "latencyTotal",
                "latencyMax", "ready", "future" },
            ticks = _samples.Select(s => new[] { s.Wall, s.EntityNet, s.Ingress, s.Pause100ns,
                s.LatencyTotal, s.LatencyMax, s.Ready, s.Future }),
        };

        public void OnOrdinary(ProbeEvent evt)
        {
            if (evt.OrdinarySeen)
                _firstDifference ??= $"seed={Seed}, tick={_tick}, duplicate ordinary event: {evt.Sequence}";
            evt.OrdinarySeen = true;
        }

        public void OnSession(ProbeEvent evt)
        {
            if (evt.BlockMs != 0)
                Thread.Sleep(evt.BlockMs);
            var value = evt.Sequence;
            for (var i = 0; i < evt.Work; i++)
                value = unchecked(value * 1664525 + 1013904223);
            evt.WorkResult = value;
            evt.Completed = Stopwatch.GetTimestamp();
            _received.Add(evt);
        }
    }

    private sealed class ProfileHandlers : EntitySystem
    {
        public Scenario? Scenario;

        public override void Initialize()
        {
            SubscribeNetworkEvent<ProbeEvent>(OnOrdinary);
            SubscribeNetworkEvent<ProbeEvent>(OnSession);
        }

        private void OnOrdinary(ProbeEvent evt) => Scenario?.OnOrdinary(evt);
        private void OnSession(ProbeEvent evt, EntitySessionEventArgs _) => Scenario?.OnSession(evt);
    }

    private sealed class ProbeEvent(uint sequence, int blockMs, int work) : EntityEventArgs
    {
        public readonly uint Sequence = sequence;
        public readonly int BlockMs = blockMs;
        public readonly int Work = work;
        public long Arrival, Completed;
        public bool OrdinarySeen;
        public uint WorkResult;
    }

    private enum Scene { Empty, Cheap, Blocking, Future }
    private readonly record struct TickSample(long Wall, long EntityNet, long Ingress, long Pause100ns,
        long LatencyTotal, long LatencyMax, long Ready, long Future);
}
