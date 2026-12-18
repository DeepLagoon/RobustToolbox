using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.GameObjects;

/// <summary>Tick-thread observations of the inbound ECS queue and synchronous broadcasts.</summary>
[CVarDefs]
internal sealed class EntityNetDiagnostics
{
    public static readonly CVarDef<int> LevelCVar = CVarDef.Create(
        "log.entitynet", 0, CVar.SERVERONLY,
        "EntityNet diagnostics: 0 off, 1 aggregate by message type, 2 include handlers and slow dispatch snapshots.");

    internal const int TimestampLimit = 4096;
    internal const int RowLimit = 64;
    private const int LogRowLimit = 8;
    private static readonly long SummaryInterval = Stopwatch.Frequency * 60L;
    private static readonly long PeakInterval = Stopwatch.Frequency * 15L;
    private static readonly long PeakThreshold = Stopwatch.Frequency / 20;

    private readonly Dictionary<MsgEntity, long> _arrival = new(ReferenceEqualityComparer.Instance);
    private readonly BoundedTimings _types = new();
    private readonly BoundedTimings _handlers = new();
    private BoundedTimings _tickTypes = new();
    private BoundedTimings _peakTypes = new();
    private BoundedTimings _tickHandlers = new();
    private BoundedTimings _peakHandlers = new();
    private readonly Action<Delegate, long> _recordHandler;
    private Sample _sample;
    private Sample _peak;
    private GameTick _peakTick;
    private long _start, _pauseStart, _nextSummary, _nextPeak;
    private long _transport, _transportPause;
    private long _ticks, _processed, _dropped, _failed, _unknownWaits, _drain, _dispatch, _wait;
    private long _transportSum, _transportPauseSum, _drainPause, _oldest, _readyDelay;
    private long _dequeue, _prepare, _ordinary, _session;
    private int _readyMax, _futureMax, _slowCount, _readyAdded;
    private bool _draining;
    private Type _handlerMessageType = null!;
    private Stage _stage;

    public EntityNetDiagnostics(int level)
    {
        Level = level;
        _recordHandler = RecordHandler;
    }

    public int Level { get; }
    private bool Detailed => Level >= 2;
    internal Sample LastSample { get; private set; }

    internal enum Stage { Dispatch, Ordinary, Session }
    internal enum Outcome { Processed, Dropped, Failed }

    public void RecordTransport(long elapsed, long pause100Ns)
    {
        _transport += elapsed;
        _transportPause += pause100Ns;
    }

    public void Enqueued(MsgEntity message, GameTick tick, long timestamp)
    {
        if (_arrival.Count < TimestampLimit)
            _arrival.TryAdd(message, timestamp);

        if (_draining && message.SourceTick <= tick)
            _readyAdded++;
    }

    public void BeginDrain(int queued, long timestamp, long pause100Ns)
    {
        _start = timestamp;
        _pauseStart = pause100Ns;
        _sample = new Sample { Queued = queued, Transport = _transport, TransportPause = _transportPause };
        _transport = _transportPause = 0;
        _readyAdded = 0;
        _draining = true;
        if (Detailed)
        {
            _tickTypes.Clear();
            _tickHandlers.Clear();
        }

        if (_nextSummary != 0)
            return;

        _nextSummary = timestamp + SummaryInterval;
        _nextPeak = timestamp + PeakInterval;
    }

    public void Dequeued(MsgEntity message, long started, long taken)
    {
        _sample.Ready++;
        _sample.Dequeue += taken - started;
        if (_arrival.Remove(message, out var arrival))
        {
            _sample.Wait += taken - arrival;
            _sample.Oldest = Math.Max(_sample.Oldest, _start - arrival);
            _sample.ReadyDelay = Math.Max(_sample.ReadyDelay, taken - Math.Max(arrival, _start));
        }
        else
        {
            _sample.UnknownWaits++;
        }
    }

    public void RecordDispatch(Type? type, long elapsed, Outcome outcome)
    {
        _sample.Dispatch += elapsed;
        switch (outcome)
        {
            case Outcome.Processed: _sample.Processed++; break;
            case Outcome.Dropped: _sample.Dropped++; break;
            case Outcome.Failed: _sample.Failed++; break;
        }

        if (type == null)
            return;

        var key = new TimingKey(type, Stage.Dispatch, null);
        _types.Add(key, elapsed);
        if (Detailed)
            _tickTypes.Add(key, elapsed);
    }

    public void RecordPreparation(long elapsed) => _sample.Prepare += elapsed;

    public Action<Delegate, long>? ObserveHandlers(Type type, Stage stage)
    {
        _handlerMessageType = type;
        _stage = stage;
        return Detailed ? _recordHandler : null;
    }

    public void RecordStage(Stage stage, long elapsed)
    {
        if (stage == Stage.Ordinary)
            _sample.Ordinary += elapsed;
        else
            _sample.Session += elapsed;
    }

    private void RecordHandler(Delegate handler, long elapsed)
    {
        var key = new TimingKey(_handlerMessageType, _stage, handler.Method);
        _handlers.Add(key, elapsed);
        _tickHandlers.Add(key, elapsed);
    }

    public void EndDrain(GameTick tick, int futureRemaining, long end, long pause100Ns)
    {
        _draining = false;
        // The heap drains every ready entry. Reentrant arrivals due this tick were not in the initial depth.
        _sample.Future = _sample.Queued - (_sample.Ready - _readyAdded);
        _sample.FutureRemaining = futureRemaining;
        _sample.ReadyAdded = _readyAdded;
        _sample.Drain = end - _start;
        _sample.DrainPause = pause100Ns - _pauseStart;
        LastSample = _sample;

        _ticks++;
        _readyMax = Math.Max(_readyMax, _sample.Ready - _readyAdded);
        _futureMax = Math.Max(_futureMax, Math.Max(_sample.Future, futureRemaining));
        _transportSum += _sample.Transport;
        _transportPauseSum += _sample.TransportPause;
        _processed += _sample.Processed;
        _dropped += _sample.Dropped;
        _failed += _sample.Failed;
        _unknownWaits += _sample.UnknownWaits;
        _wait += _sample.Wait;
        _oldest = Math.Max(_oldest, _sample.Oldest);
        _readyDelay = Math.Max(_readyDelay, _sample.ReadyDelay);
        _drain += _sample.Drain;
        _drainPause += _sample.DrainPause;
        _dequeue += _sample.Dequeue;
        _dispatch += _sample.Dispatch;
        _prepare += _sample.Prepare;
        _ordinary += _sample.Ordinary;
        _session += _sample.Session;

        if (!Detailed || _sample.Drain < PeakThreshold)
            return;

        _slowCount++;
        if (_sample.Drain <= _peak.Drain)
            return;

        _peak = _sample;
        _peakTick = tick;
        (_tickTypes, _peakTypes) = (_peakTypes, _tickTypes);
        (_tickHandlers, _peakHandlers) = (_peakHandlers, _tickHandlers);
    }

    public void Flush(ISawmill log, long now)
    {
        if (Detailed && now >= _nextPeak)
        {
            if (_slowCount != 0 && log.IsLogLevelEnabled(LogLevel.Warning))
            {
                var peak = new StringBuilder(1024);
                peak.Append(CultureInfo.InvariantCulture,
                    $"EntityNet peak tick={_peakTick.Value} peaks={_slowCount} ready_at_start={_peak.Ready - _peak.ReadyAdded} ready_added={_peak.ReadyAdded} future_at_start={_peak.Future} future_remaining={_peak.FutureRemaining}");
                peak.Append(CultureInfo.InvariantCulture,
                    $" processed={_peak.Processed} dropped={_peak.Dropped} failed={_peak.Failed} wait_unknown={_peak.UnknownWaits} wait_sum_ms={Ms(_peak.Wait):F3} oldest_ready_age_ms={Ms(_peak.Oldest):F3} ready_drain_delay_max_ms={Ms(_peak.ReadyDelay):F3}");
                peak.Append(CultureInfo.InvariantCulture,
                    $" transport_ms={Ms(_peak.Transport):F3} transport_gc_pause_ms={PauseMs(_peak.TransportPause):F3} drain_ms={Ms(_peak.Drain):F3} drain_gc_pause_ms={PauseMs(_peak.DrainPause):F3}");
                peak.Append(CultureInfo.InvariantCulture,
                    $" dequeue_ms={Ms(_peak.Dequeue):F3} dispatch_ms={Ms(_peak.Dispatch):F3} prepare_ms={Ms(_peak.Prepare):F3} ordinary_ms={Ms(_peak.Ordinary):F3} session_ms={Ms(_peak.Session):F3}");
                _peakTypes.Append(peak, "type");
                _peakHandlers.Append(peak, "handler");
                log.Warning(peak.ToString());
            }

            _nextPeak = now + PeakInterval;
            _peak = default;
            _slowCount = 0;
            _peakTypes.Clear();
            _peakHandlers.Clear();
        }

        if (now < _nextSummary)
            return;

        if (log.IsLogLevelEnabled(LogLevel.Info))
        {
            var summary = new StringBuilder(1024);
            summary.Append(CultureInfo.InvariantCulture,
                $"EntityNet summary level={Level} ticks={_ticks} ready_at_start_max={_readyMax} future_max={_futureMax} processed={_processed} dropped={_dropped} failed={_failed}");
            summary.Append(CultureInfo.InvariantCulture,
                $" wait_unknown={_unknownWaits} wait_sum_ms={Ms(_wait):F3} oldest_ready_age_max_ms={Ms(_oldest):F3} ready_drain_delay_max_ms={Ms(_readyDelay):F3}");
            summary.Append(CultureInfo.InvariantCulture,
                $" transport_sum_ms={Ms(_transportSum):F3} transport_gc_pause_sum_ms={PauseMs(_transportPauseSum):F3} drain_sum_ms={Ms(_drain):F3} drain_gc_pause_sum_ms={PauseMs(_drainPause):F3}");
            summary.Append(CultureInfo.InvariantCulture,
                $" dequeue_sum_ms={Ms(_dequeue):F3} dispatch_sum_ms={Ms(_dispatch):F3} prepare_sum_ms={Ms(_prepare):F3} ordinary_sum_ms={Ms(_ordinary):F3} session_sum_ms={Ms(_session):F3}");
            _types.Append(summary, "type");
            if (Detailed)
                _handlers.Append(summary, "handler");
            log.Info(summary.ToString());
        }

        _nextSummary = now + SummaryInterval;
        _ticks = _processed = _dropped = _failed = _unknownWaits = _wait = _oldest = _readyDelay = 0;
        _transportSum = _transportPauseSum = _drain = _drainPause = _dequeue = _dispatch = 0;
        _prepare = _ordinary = _session = 0;
        _readyMax = _futureMax = 0;
        _types.Clear();
        _handlers.Clear();
    }

    private static double Ms(long time) => time * (1000d / Stopwatch.Frequency);
    private static double PauseMs(long time) => time / (double) TimeSpan.TicksPerMillisecond;

    internal struct Sample
    {
        public int Queued, Ready, ReadyAdded, Future, FutureRemaining, Processed, Dropped, Failed, UnknownWaits;
        public long Transport, TransportPause, Drain, DrainPause, Dequeue, Dispatch, Prepare, Ordinary, Session;
        public long Wait, Oldest, ReadyDelay;
    }

    private readonly record struct TimingKey(Type Type, Stage Stage, MethodInfo? Handler);

    private sealed class BoundedTimings
    {
        private readonly Dictionary<TimingKey, (long Count, long Time)> _rows = new();
        private long _overflowCount;
        private long _overflowTime;
        // The slowest single call can be outside the bounded aggregate table or its top rows.
        private TimingKey? _slowest;
        private long _slowestTime;

        public void Add(TimingKey key, long time)
        {
            if (time > _slowestTime)
            {
                _slowest = key;
                _slowestTime = time;
            }
            if (_rows.TryGetValue(key, out var old))
                _rows[key] = (old.Count + 1, old.Time + time);
            else if (_rows.Count < RowLimit)
                _rows.Add(key, (1, time));
            else
            {
                _overflowCount++;
                _overflowTime += time;
            }
        }

        public void Append(StringBuilder output, string label)
        {
            output.Append(CultureInfo.InvariantCulture,
                $" {label}_rows={_rows.Count} {label}_overflow_calls={_overflowCount} {label}_overflow_ms={Ms(_overflowTime):F3}");
            if (_slowest is { } slowest)
                output.Append(CultureInfo.InvariantCulture,
                    $" {label}_slowest={Describe(slowest)} {label}_slowest_ms={Ms(_slowestTime):F3}");
            var n = 0;
            foreach (var (key, (count, time)) in _rows.OrderByDescending(row => row.Value.Time).Take(LogRowLimit))
            {
                n++;
                var name = Describe(key);
                output.Append(CultureInfo.InvariantCulture,
                    $" {label}{n}={name} {label}{n}_calls={count} {label}{n}_ms={Ms(time):F3}");
            }
        }

        private static string? Describe(TimingKey key) => key.Handler == null
            ? TypeName(key.Type)
            : $"{TypeName(key.Type)}/{key.Stage}/{TypeName(key.Handler.DeclaringType) ?? "<dynamic>"}.{key.Handler.Name}";

        private static string? TypeName(Type? type) => type?.IsGenericType == true
            ? type.GetGenericTypeDefinition().FullName
            : type?.FullName;

        public void Clear()
        {
            _rows.Clear();
            _overflowCount = _overflowTime = _slowestTime = 0;
            _slowest = null;
        }
    }
}
