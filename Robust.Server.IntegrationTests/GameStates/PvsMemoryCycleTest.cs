using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.Audio;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Audio;
using Robust.Shared.Audio.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Spawners;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
[NonParallelizable]
[Explicit("Local Release experiment. Set PVS_MEMORY_JSONL to the output path.")]
public sealed class PvsMemoryCycleTest : RobustIntegrationTest
{
    private const int Seed = 17031;
    private const int Threshold = 8;
    private const int ParallelCount = 2;
    private const int Page = 4096;
    private const int AudioCount = 8;
    private const string SoundPath = "/PvsMemoryCycleTest.ogg";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task RepeatedRetirement()
    {
        var path = Environment.GetEnvironmentVariable("PVS_MEMORY_JSONL")!;
        Assert.That(path, Is.Not.Null.And.Not.Empty);
        var control = Environment.GetEnvironmentVariable("PVS_MEMORY_CONTROL") == "1";
        var detailed = Environment.GetEnvironmentVariable("PVS_MEMORY_DETAIL") == "1";
        var count = int.TryParse(Environment.GetEnvironmentVariable("PVS_MEMORY_ENTITIES"), out var n) ? n : 2048;
        var recipients = int.TryParse(Environment.GetEnvironmentVariable("PVS_MEMORY_SESSIONS"), out n) ? n : 8;
        using var server = StartServer(new ServerIntegrationOptions
        {
            Pool = false,
            ExtraPrototypes = $"- type: audioMetadata\n  id: {SoundPath}\n  length: 0.1",
            CVarOverrides =
            {
                ["net.tickrate"] = "30",
                ["net.pvs"] = "true",
                ["net.pvs_async"] = "true",
                ["net.pvs_entity_initial"] = "256",
                ["net.pvs_entity_growth"] = "256",
                ["net.force_ack_threshold"] = Threshold.ToString(),
                ["thread.parallel_count"] = ParallelCount.ToString()
            }
        });
        using var client = StartClient(new ClientIntegrationOptions { Pool = false });
        using var process = Process.GetCurrentProcess();
        await Task.WhenAll(server.WaitIdleAsync(), client.WaitIdleAsync());
        var pvs = server.System<PvsSystem>();
        var entities = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var audio = server.System<AudioSystem>();
        var sessions = await server.AddDummySessions(recipients);
        EntityUid anchor = default;
        EntityUid viewer = default;
        int[] survivors = [];
        await server.WaitPost(() =>
        {
            anchor = maps.CreateMap();
            viewer = entities.SpawnEntity(null, new EntityCoordinates(anchor, Vector2.Zero));
            for (var i = 0; i < 4; i++)
                entities.SpawnEntity(null, new EntityCoordinates(anchor, new(i + 1, 0)));
            foreach (var session in sessions)
            {
                var dummyViewer = entities.SpawnEntity(null, new EntityCoordinates(anchor, Vector2.Zero));
                server.PlayerMan.SetAttachedEntity(session, dummyViewer);
                server.PlayerMan.JoinGame(session);
            }
            survivors = entities.GetEntities().Select(uid => uid.Id).Order().ToArray();
            Assert.That(server.Timing.TickRate, Is.EqualTo(30));
            Assert.That(server.CfgMan.GetCVar(CVars.ThreadParallelCount), Is.EqualTo(ParallelCount));
        });
        if (control)
            await JoinClient();
        await RunTicksSync(server, client, 12);

        var rows = new List<object>();
        var origin = Stopwatch.GetTimestamp();
        var phaseStart = origin;
        var phaseCpu = process.TotalProcessorTime;
        var type = typeof(PvsSystem);
        var flags = BindingFlags.Instance | BindingFlags.Public;
        // The three lists rotate. Read the fields again at every sample.
        var pendingField = type.GetField("_pendingReturns", Private)!;
        var incomingField = type.GetField("_incomingReturns", Private)!;
        var deletionJob = type.GetField("_deletionJob", Private)!.GetValue(pvs)!;
        var clearingField = deletionJob.GetType().GetField("ToClear", flags)!;
        var waitDeletion = type.GetMethod("WaitDeletionTask", Private)!;
        var deletionHistory = (PvsDeletionHistory)type.GetField("_deletionHistory", Private)!.GetValue(pvs)!;
        var metadataMemory = type.GetField("_metadataMemory", Private)!.GetValue(pvs)!;
        var metadataSize = metadataMemory.GetType().GetProperty("CurrentSize")!;
        var cycle = -1;
        var unloadTick = 0u;
        var unloadTime = 0L;
        await Capture("beforeWarmup");
        for (; cycle < 10; cycle++)
        {
            unloadTick = 0;
            unloadTime = 0;
            phaseStart = Stopwatch.GetTimestamp();
            phaseCpu = process.TotalProcessorTime;
            if (!control)
                await JoinClient();

            EntityUid world = default;
            MapId worldId = default;
            EntityUid[] finite = [], looped = [];
            var random = new Random(Seed);
            var loadMs = 0.0;
            await server.WaitPost(() =>
            {
                var expandStarted = Stopwatch.GetTimestamp();
                world = maps.CreateMap(out worldId);
                for (var i = 0; i < count; i++)
                    entities.SpawnEntity(null, new EntityCoordinates(world, new(random.Next(32), random.Next(32))));
                loadMs = Stopwatch.GetElapsedTime(expandStarted).TotalMilliseconds;
                if (!control)
                {
                    var specifier = new ResolvedPathSpecifier(SoundPath);
                    var coords = new EntityCoordinates(world, Vector2.Zero);
                    finite = Enumerable.Range(0, AudioCount).Select(_ => audio.PlayPvs(specifier, coords)!.Value.Entity).ToArray();
                    looped = Enumerable.Range(0, AudioCount).Select(_ =>
                        audio.PlayPvs(specifier, coords, AudioParams.Default.WithLoop(true))!.Value.Entity).ToArray();
                }
            });
            await RunTicksSync(server, client, 4);
            var remaining = 0f;
            await Capture("loaded", finite, looped, loadMs: loadMs);
            await server.WaitPost(() =>
            {
                if (!control)
                    remaining = entities.GetComponent<TimedDespawnComponent>(finite[0]).Lifetime;
                maps.SetPaused(worldId, true);
            });
            await RunTicksSync(server, client, 36);
            await server.WaitAssertion(() =>
            {
                foreach (var uid in finite)
                    Assert.That(entities.GetComponent<TimedDespawnComponent>(uid).Lifetime, Is.EqualTo(remaining));
            });
            await Capture("paused", finite, looped);
            await server.WaitPost(() => maps.SetPaused(worldId, false));
            await RunTicksSync(server, client, 36);
            await Capture("resumed", finite, looped, checkAudio: true);

            await server.WaitPost(() =>
            {
                maps.DeleteMap(worldId);
                unloadTick = server.Timing.CurTick.Value;
                unloadTime = Stopwatch.GetTimestamp();
            });
            await Capture("unloaded", finite, looped);
            await RunTicksSync(server, client, Threshold + 1);
            await Capture("quarantine");
            await RunTicksSync(server, client, Threshold + 1);
            await Capture("cleared");
            await RunTicksSync(server, client, Threshold + 1);
            await Capture("beforeExit", verify: true);
            if (!control)
                await DisconnectClient(server, client);
            else
                await RunTicksSync(server, client, 5);
            await Capture("end", verify: true);
        }

        File.WriteAllLines(path, rows.Select(row => JsonSerializer.Serialize(row)));

        async Task JoinClient()
        {
            await ConnectClient(server, client, "memory-probe");
            await RunTicksSync(server, client, 8);
            await server.WaitPost(() =>
            {
                var session = server.PlayerMan.Sessions.Single(session => !sessions.Contains(session));
                server.PlayerMan.SetAttachedEntity(session, viewer);
                server.PlayerMan.JoinGame(session);
            });
            await RunTicksSync(server, client, 5);
        }

        async Task Capture(string stage, EntityUid[]? finite = null, EntityUid[]? looped = null,
            bool verify = false, double? loadMs = null, bool checkAudio = false)
        {
            await server.WaitAssertion(() =>
            {
                var deletionStart = Stopwatch.GetTimestamp();
                pvs.ProcessDisconnections();
                waitDeletion.Invoke(pvs, null);
                var waitMs = Stopwatch.GetElapsedTime(deletionStart).TotalMilliseconds;
                var queued = ((IList)incomingField.GetValue(pvs)!).Count;
                var pending = ((IList)pendingField.GetValue(pvs)!).Count;
                var clearing = ((IList)clearingField.GetValue(deletionJob)!).Count;
                var actual = verify ? entities.GetEntities().Select(uid => uid.Id).Order().ToArray() : null;
                if (verify)
                {
                    Assert.That(actual, Is.EqualTo(survivors));
                    Assert.That(queued + pending + clearing, Is.Zero);
                    Assert.That(pvs.PlayerData.Count, Is.EqualTo(recipients + (stage == "end" && !control ? 0 : 1)));
                }

                var finished = finite?.Count(uid => !entities.EntityExists(uid)) ?? 0;
                var liveLoops = looped?.Count(uid => entities.EntityExists(uid)) ?? 0;
                if (checkAudio)
                {
                    Assert.That(finished, Is.EqualTo(control ? 0 : AudioCount));
                    Assert.That(liveLoops, Is.EqualTo(control ? 0 : AudioCount));
                }
                var timers = detailed
                    ? entities.GetEntities().Where(uid => entities.HasComponent<TimedDespawnComponent>(uid)).ToArray()
                    : null;
                var now = Stopwatch.GetTimestamp();
                process.Refresh();
                long? residentPages = detailed && OperatingSystem.IsWindows() ? 0 : null;
                long? allocatedPages = null;
                var capacity = 0L;
                foreach (var session in pvs.PlayerData.Values)
                {
                    var storage = (object)session.DataMemory;
                    capacity += (long)session.DataMemory.CurrentSize * 16;
                    if (residentPages is not null && storage is ResizableMemoryRegion<PvsData> dense)
                        residentPages += CountResident(process, dense);
                    else
                        residentPages = null;
                    if (detailed && storage.GetType().GetProperty("AllocatedPageCount") is { } countProperty)
                        allocatedPages = (allocatedPages ?? 0) + (int)countProperty.GetValue(storage)!;
                }

                rows.Add(new
                {
                    cycle, stage, control, detailed, count, recipients, Seed, ParallelCount,
                    tick = server.Timing.CurTick.Value,
                    simSeconds = server.Timing.CurTime.TotalSeconds,
                    wallMs = Stopwatch.GetElapsedTime(origin, now).TotalMilliseconds,
                    cycleMs = Stopwatch.GetElapsedTime(phaseStart, now).TotalMilliseconds,
                    cycleCpuMs = (process.TotalProcessorTime - phaseCpu).TotalMilliseconds,
                    loadMs, waitMs,
                    ecs = entities.EntityCount, uids = actual,
                    queues = new { queued, pending, clearing, deletionHistory = deletionHistory.Count },
                    oldestAtLeastTicks = unloadTick == 0 || queued + pending + clearing == 0 ? (uint?)null : server.Timing.CurTick.Value - unloadTick,
                    oldestAtLeastMs = unloadTime == 0 || queued + pending + clearing == 0 ? (double?)null : Stopwatch.GetElapsedTime(unloadTime, now).TotalMilliseconds,
                    audio = detailed ? entities.GetEntities().Count(uid => entities.HasComponent<AudioComponent>(uid)) : (int?)null,
                    timers = timers?.Length,
                    intersection = timers?.Count(uid => entities.HasComponent<AudioComponent>(uid)),
                    active = timers?.Count(uid => !entities.IsPaused(uid)),
                    paused = timers?.Count(uid => entities.IsPaused(uid)),
                    expired = timers?.Count(uid => entities.GetComponent<TimedDespawnComponent>(uid).Lifetime <= 0),
                    finiteCompleted = finished, loopAlive = liveLoops,
                    sessions = pvs.PlayerData.Count, capacity, residentPages, allocatedPages,
                    metadataCapacity = 16L * (int)metadataSize.GetValue(metadataMemory)!,
                    rss = process.WorkingSet64, privateBytes = process.PrivateMemorySize64,
                    allocated = GC.GetTotalAllocatedBytes(), managed = GC.GetTotalMemory(false),
                    gen2 = GC.CollectionCount(2), gcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds,
                    gc = GcInfo(GCKind.Any), bgGc = GcInfo(GCKind.Background),
                    runtime = Environment.Version.ToString(),
                    engine = typeof(PvsSystem).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion
                });
            });
        }
    }

    private static object GcInfo(GCKind kind)
    {
        var gc = GC.GetGCMemoryInfo(kind);
        var loh = gc.GenerationInfo.Length > 3 ? gc.GenerationInfo[3] : default;
        return new
        {
            gc.Index, gc.Generation, gc.Concurrent, gc.HeapSizeBytes, gc.TotalCommittedBytes, gc.FragmentedBytes,
            gen2Size = gc.GenerationInfo.Length > 2 ? gc.GenerationInfo[2].SizeAfterBytes : 0,
            gen2Fragmented = gc.GenerationInfo.Length > 2 ? gc.GenerationInfo[2].FragmentationAfterBytes : 0,
            lohSize = loh.SizeAfterBytes, lohFragmented = loh.FragmentationAfterBytes
        };
    }

    private static long CountResident(Process process, ResizableMemoryRegion<PvsData> memory)
    {
        var pageSize = Environment.SystemPageSize;
        Assert.That(pageSize, Is.EqualTo(Page));
        var pages = new WorkingSetEntry[(memory.CurrentSize * 16 + pageSize - 1) / pageSize];
        for (var index = 0; index < pages.Length; index++)
            pages[index].Address = GetAddress(memory) + index * pageSize;
        Assert.That(QueryWorkingSetEx(process.Handle, pages, pages.Length * IntPtr.Size * 2), Is.True);
        return pages.LongCount(entry => (entry.Flags & 1) != 0);
    }

    private static unsafe nint GetAddress(ResizableMemoryRegion<PvsData> memory) => (nint)memory.BaseAddress;

    [StructLayout(LayoutKind.Sequential)]
    private struct WorkingSetEntry
    {
        public nint Address;
        public nuint Flags;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryWorkingSetEx(nint process, [In, Out] WorkingSetEntry[] info, int bytes);
}
