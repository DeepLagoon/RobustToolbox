using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Robust.Server.Diagnostics;
using Robust.Shared.Configuration;
using Robust.Shared.Log;

namespace Robust.UnitTesting.Server;

[TestFixture]
public sealed class MemoryDiagnosticsTest
{
    private sealed class Settings
    {
        public readonly Dictionary<string, Action<int>> Integers = new();
        public readonly Dictionary<string, Action<string>> Strings = new();
        public readonly ConcurrentQueue<(string Line, int Thread)> Lines = new();
        public readonly Mock<IConfigurationManager> Configuration = new();
        public readonly Mock<ISawmill> Log = new();

        public Settings()
        {
            Configuration.Setup(cfg => cfg.OnValueChanged(It.IsAny<CVarDef<int>>(), It.IsAny<Action<int>>(), true))
                .Callback<CVarDef<int>, Action<int>, bool>((definition, callback, _) =>
                { Integers[definition.Name] = callback; callback((int)definition.DefaultValue); });
            Configuration.Setup(cfg => cfg.OnValueChanged(It.IsAny<CVarDef<string>>(), It.IsAny<Action<string>>(), true))
                .Callback<CVarDef<string>, Action<string>, bool>((definition, callback, _) =>
                { Strings[definition.Name] = callback; callback((string)definition.DefaultValue); });
            Log.Setup(log => log.Info(It.IsAny<string>())).Callback<string>(line => Lines.Enqueue((line, Environment.CurrentManagedThreadId)));
        }
        public void Level(int level) => Integers[ServerMemoryDiagnostics.Level.Name](level);
    }

    [Test]
    public void CountersRejectUnboundedAndUnsafeInput()
    {
        var counters = new MemoryDiagnosticCounters();
        for (var index = 0; index < MemoryDiagnosticCounters.Limit + 50; index++) counters.Add("queue." + index, index);
        counters.Add("private\nplayer", 1);
        counters.Add("negative", -1);
        counters.Add(new string('x', 97), 1);
        counters.Add("queue.0", 33);
        Assert.Multiple(() =>
        {
            Assert.That(counters.Values.Count, Is.EqualTo(MemoryDiagnosticCounters.Limit));
            Assert.That(counters.Dropped, Is.EqualTo(53));
            Assert.That(counters.Values["queue.0"], Is.EqualTo(33));
        });
    }

    [Test]
    public void ObservedPauseIsSeparateFromIntervalAndAssociatedWithOneCollection()
    {
        var window = new ServerMemoryDiagnostics.GcWindow();
        window.Observe(10, TimeSpan.FromMilliseconds(90), 3, 2, 1024,
            [TimeSpan.FromMilliseconds(35), TimeSpan.FromMilliseconds(55)]);
        window.Observe(11, TimeSpan.FromMilliseconds(62), 4, 1, 2000, [TimeSpan.FromMilliseconds(62)]);
        window.Observe(12, TimeSpan.FromMilliseconds(12), 5, 2, 123,
            [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(12)]);
        window.Observe(13, TimeSpan.FromMilliseconds(115), 5, 2, 123, default);
        Assert.Multiple(() =>
        {
            Assert.That(window.MaxInterval.TotalMilliseconds, Is.EqualTo(115));
            Assert.That(window.Pause.TotalMilliseconds, Is.EqualTo(62));
            Assert.That(window.Generation, Is.EqualTo(1));
            Assert.That(window.Tick, Is.EqualTo(11));
            Assert.That(window.Index, Is.EqualTo(4));
            Assert.That(window.PromotedBytes, Is.EqualTo(2000));
        });
    }

    [Test]
    public async Task DisabledDoesNoCounterWorkAndSummaryUsesWorkerLog()
    {
        var settings = new Settings();
        var memory = new ServerMemoryDiagnostics();
        memory.Initialize(settings.Configuration.Object, settings.Log.Object, null);
        var thread = Environment.CurrentManagedThreadId;
        var calls = 0;
        memory.CollectCounters += counters =>
        {
            Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(thread));
            calls++;
            counters.Add("test.queue", 42);
        };
        settings.Level(0);
        memory.Update(5);
        Assert.That(calls, Is.Zero);
        Assert.That(settings.Lines, Is.Empty);
        settings.Level(1);
        memory.Update(6);
        await WaitUntil(() => !settings.Lines.IsEmpty);
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(settings.Lines.TryPeek(out var log), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(log.Thread, Is.Not.EqualTo(thread));
            Assert.That(log.Line, Does.Contain("gc_config_datas=").And.Contain("gc_config_gen0_max_bytes="));
            Assert.That(log.Line, Does.Contain("gc_observed_peak_ms=0.000").And.Contain("gc_max_tick_interval_ms=0.000"));
            Assert.That(log.Line, Does.Contain("test.queue=42").And.Contain("tick=6").And.Contain("loh_after_bytes="));
        });
        memory.Shutdown();
    }

    [Test]
    public void CapturesRequireOptInAndDumpsRequireExplicitPauseConfirmation()
    {
        var settings = new Settings();
        var memory = new ServerMemoryDiagnostics();
        memory.Initialize(settings.Configuration.Object, settings.Log.Object, null);
        Assert.That(memory.StartCapture("gc"), Does.StartWith("REFUSED"));
        settings.Level(2);
        Assert.That(memory.StartCapture("heap", confirmPause: true), Does.StartWith("REFUSED"));
        Assert.That(memory.StartCapture("allocations", 301), Does.StartWith("REFUSED"));
        settings.Level(3);
        Assert.That(memory.StartCapture("gcdump"), Does.Contain("append confirm-pause"));
        Assert.That(memory.StartCapture("heap", confirmPause: true), Does.Contain("physical user-data"));
        memory.Shutdown();
    }

    [Test]
    public async Task MissingToolReportsFailureWithoutBlockingAndEnforcesCooldown()
    {
        var root = Path.Combine(Path.GetTempPath(), "robust-memory-test-" + Guid.NewGuid().ToString("N"));
        var settings = new Settings();
        var memory = new ServerMemoryDiagnostics();
        try
        {
            memory.Initialize(settings.Configuration.Object, settings.Log.Object, root);
            settings.Level(2);
            settings.Strings[ServerMemoryDiagnostics.TraceTool.Name](Path.Combine(root, "missing-tool"));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.That(memory.StartCapture("gc", 5), Does.StartWith("STARTED"));
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)));
            await WaitUntil(() => memory.Status.Contains("capture_running=False"));
            Assert.That(memory.Status, Does.Contain("failed_gc"));
            Assert.That(memory.StartCapture("gc", 5), Does.Contain("cooldown"));
            Assert.That(Directory.GetFiles(root, "*.json", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }
        finally
        {
            memory.Shutdown();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Test]
    public void ToolInvocationUsesArgumentsWithoutShellAndBoundedTraceBuffer()
    {
        var method = typeof(ServerMemoryDiagnostics).GetMethod("ToolArguments", BindingFlags.Static | BindingFlags.NonPublic)!;
        var args = (ProcessStartInfo)method.Invoke(null, ["dotnet-trace", "allocations", 5, 123, "path with spaces & symbols.nettrace"])!;
        Assert.Multiple(() =>
        {
            Assert.That(args.UseShellExecute, Is.False);
            Assert.That(args.CreateNoWindow, Is.True);
            Assert.That(args.ArgumentList, Does.Contain("gc-verbose").And.Contain("16").And.Contain("00:00:00:05"));
            Assert.That(args.ArgumentList, Does.Contain("path with spaces & symbols.nettrace"));
        });
    }

    [Test]
    public async Task SlowLogSinkCannotBuildAnUnboundedReportQueue()
    {
        var settings = new Settings();
        var memory = new ServerMemoryDiagnostics();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        settings.Log.Setup(log => log.Info(It.IsAny<string>())).Callback<string>(_ =>
        {
            entered.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        });
        memory.Initialize(settings.Configuration.Object, settings.Log.Object, null);
        var calls = 0;
        memory.CollectCounters += _ => calls++;
        try
        {
            memory.Update(1);
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            for (uint index = 2; index <= 22; index++)
            {
                typeof(ServerMemoryDiagnostics).GetField("_nextPoll", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(memory, 0L);
                typeof(ServerMemoryDiagnostics).GetField("_nextSummary", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(memory, 0L);
                memory.Update(index);
            }
            Assert.That(calls, Is.EqualTo(1));
            Assert.That((long)typeof(ServerMemoryDiagnostics).GetField("_droppedReports", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(memory)!, Is.EqualTo(21));
        }
        finally
        {
            release.Set();
            await WaitUntil(() => (int)typeof(ServerMemoryDiagnostics).GetField("_summaryInFlight", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(memory)! == 0);
            memory.Shutdown();
        }
    }

    [Test]
    public async Task ExistingHeapEvidenceRefusesAnotherDumpBeforeStartingTool()
    {
        var root = Path.Combine(Path.GetTempPath(), "robust-memory-test-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(root, "Diagnostics", "Memory");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "memory-first.dmp"), "evidence");
        File.WriteAllText(Path.Combine(directory, "memory-second.dmp"), "evidence");
        var settings = new Settings();
        var memory = new ServerMemoryDiagnostics();
        try
        {
            memory.Initialize(settings.Configuration.Object, settings.Log.Object, root);
            settings.Level(3);
            settings.Strings[ServerMemoryDiagnostics.DumpTool.Name](Path.Combine(root, "must-not-run"));
            Assert.That(memory.StartCapture("heap", confirmPause: true), Does.StartWith("STARTED"));
            await WaitUntil(() => memory.Status.Contains("capture_running=False"));
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(2));
            Assert.That(settings.Lines, Has.Some.Matches<(string Line, int Thread)>(entry => entry.Line.Contains("Two heap snapshots already exist")));
        }
        finally
        {
            memory.Shutdown();
            Directory.Delete(root, true);
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            if (started.Elapsed > TimeSpan.FromSeconds(10)) Assert.Fail("Diagnostic worker did not finish.");
            await Task.Delay(10);
        }
    }
}
