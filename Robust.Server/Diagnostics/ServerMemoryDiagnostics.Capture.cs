using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.Diagnostics;

public sealed partial class ServerMemoryDiagnostics
{
    private const long TraceLimit = 64L * 1024 * 1024;
    private const long DirectoryLimit = 64L * 1024 * 1024 * 1024;
    private readonly object _captureLock = new();
    private CancellationTokenSource? _captureCancellation;
    private int _captureInFlight;
    private string _captureStatus = "idle";
    private long _nextCapture;

    public string Status => $"memory_level={_level} capture_running={Volatile.Read(ref _captureInFlight) != 0} status={Volatile.Read(ref _captureStatus)} directory={_directory ?? "unavailable"}";

    /// <summary>Game-thread entry point. Never waits for a tool, writes files, or forces a GC here.</summary>
    public string StartCapture(string kind, int seconds = 30, bool confirmPause = false)
    {
        var dump = kind is "heap" or "gcdump";
        if (kind is not ("gc" or "allocations" or "heap" or "gcdump")) return "REFUSED: unknown capture kind.";
        if (!_initialized || _level < (dump ? 3 : 2)) return "REFUSED: enable log.memory_diagnostics 2 for traces or 3 for manual dumps.";
        if (dump && !confirmPause) return "REFUSED: dump may suspend the game; append confirm-pause. gcdump forces a full GC.";
        if (!dump && seconds is < 5 or > 300) return "REFUSED: trace duration must be 5–300 seconds.";
        if (_directory == null) return "REFUSED: physical user-data directory is unavailable.";
        var now = Stopwatch.GetTimestamp();
        if (now < _nextCapture) return "REFUSED: diagnostic capture cooldown (at least 5 minutes between starts).";
        if (Interlocked.CompareExchange(ref _captureInFlight, 1, 0) != 0) return "REFUSED: another capture is already running.";
        try
        {
            var counters = new MemoryDiagnosticCounters();
            try { CollectCounters?.Invoke(counters); }
            catch (Exception) { counters.Add("diagnostic.counter_errors", 1); }
            var tool = kind switch { "heap" => _dumpTool, "gcdump" => _gcDumpTool, _ => _traceTool };
            var request = new CaptureRequest(kind, seconds, tool, _directory, _runId, _tick,
                Math.Max(GC.GetGCMemoryInfo().HeapSizeBytes, GC.GetTotalMemory(false)), Environment.WorkingSet,
                counters, DateTime.UtcNow);
            CancellationTokenSource cancellation;
            lock (_captureLock) _captureCancellation = cancellation = new CancellationTokenSource();
            _nextCapture = now + 300 * Stopwatch.Frequency;
            Volatile.Write(ref _captureStatus, "queued_" + kind);
            _ = Task.Run(() => RunCapture(request, cancellation));
            return dump
                ? "STARTED: manual dump on worker; the runtime may pause. Status: memdiag status. Stop: memdiag stop (cannot undo an ongoing runtime pause)."
                : "STARTED: bounded " + kind + " trace; stops automatically. Status: memdiag status.";
        }
        catch (Exception error)
        {
            Volatile.Write(ref _captureInFlight, 0);
            return "FAILED: " + error.GetType().Name;
        }
    }

    public string CancelCapture()
    {
        lock (_captureLock) _captureCancellation?.Cancel();
        return "Cancellation requested; diagnostic tools stop asynchronously. No game settings or GC policy were changed.";
    }

    internal static ProcessStartInfo ToolArguments(string tool, string kind, int seconds, int pid, string output)
    {
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true,
        };
        foreach (var argument in new[] { "collect", "--process-id", pid.ToString(CultureInfo.InvariantCulture), "--output", output })
            start.ArgumentList.Add(argument);
        if (kind is "gc" or "allocations")
        {
            start.ArgumentList.Add("--profile");
            start.ArgumentList.Add(kind == "gc" ? "gc-collect" : "gc-verbose");
            start.ArgumentList.Add("--buffersize"); start.ArgumentList.Add("16");
            start.ArgumentList.Add("--buffering-mode"); start.ArgumentList.Add("Drop");
            // Collection-only traces do not need a potentially expensive method/assembly rundown.
            if (kind == "gc") { start.ArgumentList.Add("--rundown"); start.ArgumentList.Add("false"); }
            start.ArgumentList.Add("--duration"); start.ArgumentList.Add(TimeSpan.FromSeconds(seconds).ToString(@"dd\:hh\:mm\:ss", CultureInfo.InvariantCulture));
        }
        else if (kind == "heap")
        {
            start.ArgumentList.Add("--type"); start.ArgumentList.Add("Heap");
        }
        else
        {
            start.ArgumentList.Add("--timeout"); start.ArgumentList.Add("120");
        }
        return start;
    }

    private async Task RunCapture(CaptureRequest request, CancellationTokenSource cancellation)
    {
        var dump = request.Kind is "heap" or "gcdump";
        var id = "memory-" + request.Utc.ToString("yyyyMMddTHHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
        var extension = request.Kind switch { "heap" => ".dmp", "gcdump" => ".gcdump", _ => ".nettrace" };
        var output = Path.Combine(request.Directory, id + extension);
        var outcome = "failed";
        var details = "";
        var started = Stopwatch.GetTimestamp();
        int? exitCode = null;
        Process? process = null;
        var storageReady = false;
        try
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(request.Directory);
            else Directory.CreateDirectory(request.Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            CheckStorage(request, dump);
            storageReady = true;
            Volatile.Write(ref _captureStatus, "running_" + request.Kind);
            SafeLog($"Memory capture started: run={request.Run} tick={request.Tick} kind={request.Kind} pid={Environment.ProcessId} file={output} forced_gc={request.Kind == "gcdump"}");
            process = Process.Start(ToolArguments(request.Tool, request.Kind, request.Seconds, Environment.ProcessId, output))
                ?? throw new IOException("Diagnostic tool did not start.");
            var stdout = ReadBounded(process.StandardOutput);
            var stderr = ReadBounded(process.StandardError);
            var deadline = TimeSpan.FromSeconds(dump ? 180 : request.Seconds + 30);
            while (!process.HasExited)
            {
                if (cancellation.IsCancellationRequested) { outcome = "cancelled"; break; }
                if (Stopwatch.GetElapsedTime(started) > deadline) { outcome = "timeout"; break; }
                if (File.Exists(output) && new FileInfo(output).Length > (dump ? DirectoryLimit : TraceLimit))
                { outcome = "size_limit"; break; }
                await Task.Delay(250).ConfigureAwait(false);
            }
            if (!process.HasExited)
            {
                // Enter gracefully ends dotnet-trace and lets it write its footer/rundown.
                if (!dump)
                {
                    try { await process.StandardInput.WriteLineAsync().ConfigureAwait(false); }
                    catch (IOException) { }
                    await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(5000)).ConfigureAwait(false);
                }
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            exitCode = process.ExitCode;
            details = (await stdout.ConfigureAwait(false)) + (await stderr.ConfigureAwait(false));
            if (outcome == "failed") outcome = exitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0 ? "complete" : "tool_failed";
            if (outcome == "complete" && new FileInfo(output).Length > (dump ? DirectoryLimit : TraceLimit)) outcome = "size_limit";
            if (File.Exists(output) && !OperatingSystem.IsWindows()) File.SetUnixFileMode(output, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (OperationCanceledException) { outcome = "cancelled"; }
        catch (Exception error) { details = error.GetType().Name + ": " + error.Message; }
        finally
        {
            try
            {
                if (process is { HasExited: false }) process.Kill(entireProcessTree: true);
                process?.Dispose();
                if (storageReady)
                {
                    var manifest = new
                    {
                        run = request.Run, utc = request.Utc, tick = request.Tick, pid = Environment.ProcessId,
                        runtime = Environment.Version.ToString(), engine = typeof(ServerMemoryDiagnostics).Assembly.GetName().Version?.ToString(),
                        engine_mvid = typeof(ServerMemoryDiagnostics).Module.ModuleVersionId,
                        kind = request.Kind, forced_gc = request.Kind == "gcdump", outcome, exit_code = exitCode,
                        elapsed_ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                        output, heap_at_request = request.Heap, working_set_at_request = request.WorkingSet,
                        counters = request.Counters.Values, details,
                        incomplete = outcome != "complete",
                    };
                    var manifestPath = Path.Combine(request.Directory, id + ".json");
                    await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(manifest)).ConfigureAwait(false);
                    if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(manifestPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
            catch (Exception error) { SafeLog("Memory capture finalization failed: " + error.GetType().Name); }
            Volatile.Write(ref _captureStatus, outcome + "_" + request.Kind + ":" + output);
            SafeLog($"Memory capture finished: kind={request.Kind} outcome={outcome} file={output} exit_code={exitCode} manifest={storageReady} detail={(storageReady ? "see_manifest" : details)}");
            lock (_captureLock)
            {
                if (ReferenceEquals(_captureCancellation, cancellation)) _captureCancellation = null;
                cancellation.Dispose();
            }
            Volatile.Write(ref _captureInFlight, 0);
        }
    }

    private static void CheckStorage(CaptureRequest request, bool dump)
    {
        // Never remove heap evidence automatically. Trace retention is bounded, including failed attempts/manifests.
        var files = new DirectoryInfo(request.Directory).EnumerateFiles("memory-*").Take(257).ToArray();
        if (files.Length > 254) throw new IOException("Too many diagnostic artifacts; archive them before another capture.");
        if (!dump)
        {
            var traces = files.Where(file => file.Extension == ".nettrace").OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
            foreach (var trace in traces.Skip(7))
            {
                trace.Delete();
                var manifest = Path.ChangeExtension(trace.FullName, ".json");
                if (File.Exists(manifest)) File.Delete(manifest);
            }
        }
        else if (files.Count(file => file.Extension is ".dmp" or ".gcdump") >= 2)
            throw new IOException("Two heap snapshots already exist; archive them before another dump.");
        var used = files.Where(file => file.Exists).Sum(file => file.Length);
        var reserve = dump ? Math.Max(request.Heap, request.WorkingSet) + 512L * 1024 * 1024 : TraceLimit;
        if (used + reserve > DirectoryLimit) throw new IOException("Diagnostic storage budget would be exceeded.");
        // The user-data directory can be on a different mount from '/' on Linux.
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullPath = Path.GetFullPath(request.Directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var drive = DriveInfo.GetDrives()
            .Where(candidate => fullPath.StartsWith(candidate.Name.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
            .OrderByDescending(candidate => candidate.Name.Length).First();
        if (drive.AvailableFreeSpace < reserve) throw new IOException("Insufficient free disk space for the diagnostic capture.");
    }

    private static async Task<string> ReadBounded(StreamReader reader)
    {
        var text = new StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer).ConfigureAwait(false)) != 0)
        {
            var remaining = 8192 - text.Length;
            if (remaining > 0) text.Append(buffer, 0, Math.Min(count, remaining));
        }
        return text.ToString();
    }

    private sealed record CaptureRequest(string Kind, int Seconds, string Tool, string Directory, string Run, uint Tick,
        long Heap, long WorkingSet, MemoryDiagnosticCounters Counters, DateTime Utc);
}
