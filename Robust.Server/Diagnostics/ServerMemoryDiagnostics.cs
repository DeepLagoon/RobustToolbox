using System;
using System.Globalization;
using System.IO;
using System.Runtime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.Diagnostics;

/// <summary>Cheap snapshots on the tick thread; formatting, I/O and diagnostic tools on workers.</summary>
[CVarDefs]
public sealed partial class ServerMemoryDiagnostics
{
    public static readonly CVarDef<int> Level = CVarDef.Create("log.memory_diagnostics", 1, CVar.SERVERONLY,
        "0 off; 1 scalar memory summaries; 2 bounded GC traces; 3 also permits explicitly confirmed heap dumps.");
    public static readonly CVarDef<int> Interval = CVarDef.Create("log.memory_interval", 60, CVar.SERVERONLY);
    public static readonly CVarDef<int> TraceInterval = CVarDef.Create("log.memory_trace_interval", 1800, CVar.SERVERONLY,
        "Seconds between automatic gc-collect traces; 0 disables automatic tracing.");
    public static readonly CVarDef<int> TraceSeconds = CVarDef.Create("log.memory_trace_seconds", 60, CVar.SERVERONLY);
    public static readonly CVarDef<string> TraceTool = CVarDef.Create("log.memory_trace_tool", "dotnet-trace", CVar.SERVERONLY);
    public static readonly CVarDef<string> DumpTool = CVarDef.Create("log.memory_dump_tool", "dotnet-dump", CVar.SERVERONLY);
    public static readonly CVarDef<string> GcDumpTool = CVarDef.Create("log.memory_gcdump_tool", "dotnet-gcdump", CVar.SERVERONLY);

    /// <summary>Called only on the game thread at summary intervals. Sources must read bounded/O(1) counters.</summary>
    public event Action<MemoryDiagnosticCounters>? CollectCounters;
    private ISawmill _log = default!;
    private string? _directory;
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private int _level, _interval = 60, _traceInterval = 1800, _traceSeconds = 60;
    private string _traceTool = "dotnet-trace", _dumpTool = "dotnet-dump", _gcDumpTool = "dotnet-gcdump";
    private long _nextPoll, _nextSummary, _nextAutomaticTrace, _previousAt, _previousAllocated;
    private TimeSpan _previousPause;
    private int _summaryInFlight;
    private long _droppedReports;
    private long _lastWorkerTicks;
    private uint _tick;
    private bool _initialized;

    public void Initialize(IConfigurationManager configuration, ISawmill log, string? userDataDirectory)
    {
        if (_initialized) throw new InvalidOperationException("Memory diagnostics already initialized.");
        _initialized = true;
        _log = log;
        _directory = userDataDirectory == null ? null : Path.Combine(userDataDirectory, "Diagnostics", "Memory");
        configuration.OnValueChanged(Level, OnLevel, true);
        configuration.OnValueChanged(Interval, value => _interval = Math.Clamp(value, 10, 3600), true);
        configuration.OnValueChanged(TraceInterval, value => _traceInterval = value == 0 ? 0 : Math.Clamp(value, 300, 86400), true);
        configuration.OnValueChanged(TraceSeconds, value => _traceSeconds = Math.Clamp(value, 5, 300), true);
        configuration.OnValueChanged(TraceTool, value => _traceTool = value, true);
        configuration.OnValueChanged(DumpTool, value => _dumpTool = value, true);
        configuration.OnValueChanged(GcDumpTool, value => _gcDumpTool = value, true);
    }

    private void OnLevel(int value)
    {
        var level = Math.Clamp(value, 0, 3);
        if (level == _level) return;
        var previous = _level;
        Volatile.Write(ref _level, level);
        _nextSummary = _nextAutomaticTrace = 0;
        _previousAt = 0;
        if (level < previous) CancelCapture();
    }

    public void Update(uint tick)
    {
        _tick = tick;
        if (_level == 0) return;
        var now = Stopwatch.GetTimestamp();
        if (now < _nextPoll) return;
        _nextPoll = now + Stopwatch.Frequency;
        if (_level >= 2 && _traceInterval > 0 && now >= _nextAutomaticTrace)
        {
            // A failed/missing collector is retried at the same bounded interval, never every tick.
            _nextAutomaticTrace = now + _traceInterval * Stopwatch.Frequency;
            StartCapture("gc", _traceSeconds);
        }
        if (now < _nextSummary) return;
        _nextSummary = now + _interval * Stopwatch.Frequency;
        if (Interlocked.CompareExchange(ref _summaryInFlight, 1, 0) != 0)
        {
            Interlocked.Increment(ref _droppedReports);
            return;
        }
        try
        {
            var allocationStart = GC.GetAllocatedBytesForCurrentThread();
            var counters = new MemoryDiagnosticCounters();
            try { CollectCounters?.Invoke(counters); }
            catch (Exception) { counters.Add("diagnostic.counter_errors", 1); }
            var sample = CaptureSample(counters, now, allocationStart);
            _ = Task.Run(() => WriteSample(sample));
        }
        catch (Exception)
        {
            Interlocked.Increment(ref _droppedReports);
            Volatile.Write(ref _summaryInFlight, 0);
        }
    }

    private MemorySample CaptureSample(MemoryDiagnosticCounters counters, long now, long allocationStart)
    {
        var allocated = GC.GetTotalAllocatedBytes(false);
        var pause = GC.GetTotalPauseDuration();
        var window = _previousAt == 0 ? 0 : Stopwatch.GetElapsedTime(_previousAt, now).TotalSeconds;
        var sample = new MemorySample(DateTime.UtcNow, _tick, GC.GetGCMemoryInfo(), GC.GetGCMemoryInfo(GCKind.FullBlocking),
            GC.GetGCMemoryInfo(GCKind.Background), GC.GetTotalMemory(false), Environment.WorkingSet,
            window, window == 0 ? 0 : Math.Max(0, allocated - _previousAllocated),
            window == 0 ? 0 : Math.Max(0, (pause - _previousPause).TotalMilliseconds),
            Stopwatch.GetElapsedTime(now).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocationStart, counters);
        _previousAt = now;
        _previousAllocated = allocated;
        _previousPause = pause;
        return sample;
    }

    private void WriteSample(MemorySample sample)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (_level == 0) return;
            var line = new StringBuilder(2048);
            line.Append(CultureInfo.InvariantCulture,
                $"Memory diagnostic summary: run={_runId} utc={sample.Utc:O} tick={sample.Tick} pid={Environment.ProcessId} server_gc={GCSettings.IsServerGC} latency={GCSettings.LatencyMode} window_s={sample.Window:F2} allocated_bytes={sample.Allocated} gc_pause_ms={sample.PauseMs:F2} managed_current_bytes={sample.Managed} working_set_bytes={sample.WorkingSet} capture_main_ms={sample.CaptureMs:F3} capture_main_allocated_bytes={sample.CaptureAllocated} previous_worker_ms={Interlocked.Read(ref _lastWorkerTicks) * 1000d / Stopwatch.Frequency:F3} reports_dropped={Interlocked.Read(ref _droppedReports)} counters_dropped={sample.Counters.Dropped}");
            AppendGc(line, "last", sample.Last);
            AppendGc(line, "blocking", sample.Blocking);
            AppendGc(line, "background", sample.Background);
            foreach (var (name, value) in sample.Counters.Values) line.Append(CultureInfo.InvariantCulture, $" {name}={value}");
            SafeLog(line.ToString());
        }
        catch (Exception) { Interlocked.Increment(ref _droppedReports); }
        finally
        {
            Interlocked.Exchange(ref _lastWorkerTicks, Stopwatch.GetTimestamp() - started);
            Volatile.Write(ref _summaryInFlight, 0);
        }
    }

    private static void AppendGc(StringBuilder line, string prefix, GCMemoryInfo info)
    {
        line.Append(CultureInfo.InvariantCulture,
            $" {prefix}_gc_index={info.Index} {prefix}_gc_generation={info.Generation} {prefix}_heap_bytes={info.HeapSizeBytes} {prefix}_fragmented_bytes={info.FragmentedBytes} {prefix}_committed_bytes={info.TotalCommittedBytes} {prefix}_promoted_bytes={info.PromotedBytes} {prefix}_pinned={info.PinnedObjectsCount} {prefix}_finalizers={info.FinalizationPendingCount} {prefix}_compacted={info.Compacted} {prefix}_concurrent={info.Concurrent} {prefix}_memory_load_bytes={info.MemoryLoadBytes} {prefix}_memory_limit_bytes={info.TotalAvailableMemoryBytes}");
        double pauseMs = 0;
        foreach (var pause in info.PauseDurations) pauseMs += pause.TotalMilliseconds;
        line.Append(CultureInfo.InvariantCulture, $" {prefix}_pause_ms={pauseMs:F3}");
        if (prefix != "last") return;
        var generations = info.GenerationInfo;
        for (var index = 0; index < generations.Length; index++)
        {
            var generation = generations[index];
            var name = index switch { 3 => "loh", 4 => "poh", _ => "gen" + index };
            line.Append(CultureInfo.InvariantCulture,
                $" {name}_before_bytes={generation.SizeBeforeBytes} {name}_after_bytes={generation.SizeAfterBytes} {name}_fragmented_after_bytes={generation.FragmentationAfterBytes}");
        }
    }

    private void SafeLog(string line)
    {
        try { _log.Info(line); }
        catch (Exception) { Interlocked.Increment(ref _droppedReports); }
    }

    public void Shutdown()
    {
        Volatile.Write(ref _level, 0);
        CancelCapture();
        CollectCounters = null;
    }

    private sealed record MemorySample(DateTime Utc, uint Tick, GCMemoryInfo Last, GCMemoryInfo Blocking,
        GCMemoryInfo Background, long Managed, long WorkingSet, double Window, long Allocated, double PauseMs,
        double CaptureMs, long CaptureAllocated, MemoryDiagnosticCounters Counters);
}
