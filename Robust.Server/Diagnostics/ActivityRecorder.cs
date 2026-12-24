using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

namespace Robust.Server.Diagnostics;

/// <summary>
/// Single writer (game thread), read by the independent Control service. All offsets are
/// little endian. Publish a complete pending record before dispatch. Completion changes
/// one aligned word, so a fatal callback cannot erase the triggering request.
/// </summary>
internal sealed unsafe class ActivityRecorder : IDisposable
{
    internal const int Header = 128, Width = 112, Normal = 65536, Priority = 2048;
    private const int Size = Header + (Normal + Priority) * Width;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _data;
    private long _first = 1, _firstImportant = 1;
    private readonly Dictionary<Guid, Traffic> _accounts = new();
    public int Round { get; set; }
    public string Path { get; }
    public int Count => _accounts.Count;

    private sealed class Traffic
    {
        public long Until;
        public long Second;
        public int Packets;
        public long Bytes;
        public int HotSeconds;
        public long LastAlarm;
    }

    // Always opened on a worker. Preallocate and touch pages before attaching to the game.
    public ActivityRecorder(string root)
    {
        if (!BitConverter.IsLittleEndian || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException();
        Path = System.IO.Path.Combine(root, $"observation-{Environment.ProcessId}-{Guid.NewGuid():N}.ring");
        using var file = new FileStream(Path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite | FileShare.Delete, PreallocationSize = Size
        });
        file.SetLength(Size);
        using var mapped = MemoryMappedFile.CreateFromFile(file, null, Size,
            MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, true);
        _view = mapped.CreateViewAccessor();
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref _data);
        new Span<byte>(_data, Size).Clear();
        Word(8) = Environment.ProcessId;
        Word(16) = Word(24) = Now;
        // Header: tag, PID, opened, heartbeat, ordinary/priority tails, drops, clean exit.
        Volatile.Write(ref Word(0), 0x31474E49524C4444L);
    }

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private ref long Word(int offset) => ref *(long*) (_data + offset);
    private static int Offset(long seq, bool important) => Header + Width *
        ((important ? Normal : 0) + (int) ((seq - 1) & ((important ? Priority : Normal) - 1)));

    public void Configure(IReadOnlyDictionary<Guid, long> expires)
    {
        foreach (var id in _accounts.Keys)
            if (!expires.ContainsKey(id))
                _accounts.Remove(id);
        foreach (var (id, until) in expires)
        {
            if (!_accounts.TryGetValue(id, out var item))
                _accounts.Add(id, item = new Traffic());
            item.Until = until;
        }
    }

    private static bool Active(Traffic item, long now) => item.Until == 0 || item.Until > now;

    public void Tick()
    {
        if (_data == null)
            return;
        var now = Now;
        Volatile.Write(ref Word(24), now);
        Retire(ref _first, false, now);
        Retire(ref _firstImportant, true, now);
    }

    private void Retire(ref long first, bool important, long now)
    {
        var tail = Word(important ? 40 : 32);
        for (var i = 0; i < 256 && first <= tail; i++, first++)
        {
            var offset = Offset(first, important);
            if (Word(offset + 8) > now - 120000)
                break;
            Interlocked.Exchange(ref Word(offset), 0);
            new Span<byte>(_data + offset + 8, Width - 8).Clear();
        }
    }

    private long Write(Guid user, string name, int bytes, byte state, long now)
    {
        var important = state != 0;
        ref var tail = ref Word(important ? 40 : 32);
        var seq = tail + 1;
        var off = Offset(seq, important);
        var previous = Interlocked.Exchange(ref Word(off), 0);
        if (previous != 0)
        {
            if (Word(off + 8) > now - 120000)
                Word(48)++;
            if (important)
                _firstImportant = previous + 1;
            else
                _first = previous + 1;
        }

        Word(off + 8) = now;
        user.TryWriteBytes(new Span<byte>(_data + off + 16, 16));
        *(int*) (_data + off + 32) = bytes;
        *(int*) (_data + off + 36) = Round;
        Word(off + 40) = state;
        var text = new Span<byte>(_data + off + 56, Width - 56);
        var n = Encoding.ASCII.GetBytes(name.AsSpan(0, Math.Min(name.Length, text.Length)), text);
        text[n..].Clear();
        Word(off + 48) = Stopwatch.GetTimestamp();
        Volatile.Write(ref Word(off), seq);
        Volatile.Write(ref tail, seq);
        return seq;
    }

    public long Begin(Guid user, Type type, int bytes)
    {
        if (_data == null || !_accounts.TryGetValue(user, out var traffic))
            return 0;
        var now = Now;
        if (!Active(traffic, now))
            return 0;
        var second = now / 1000;
        if (second != traffic.Second)
        {
            if (second != traffic.Second + 1)
                traffic.HotSeconds = 0;
            else if (traffic.Packets >= 400 || traffic.Bytes >= 2 * 1024 * 1024)
                traffic.HotSeconds++;
            else
                traffic.HotSeconds = 0;
            if (traffic.HotSeconds >= 3 && now - traffic.LastAlarm >= 30000)
            {
                Write(user, "sustained_rate", 0, 6, now);
                traffic.LastAlarm = now;
            }
            traffic.Second = second;
            traffic.Packets = 0;
            traffic.Bytes = 0;
        }
        traffic.Packets++;
        traffic.Bytes += bytes;
        return Write(user, type.Name, bytes, 0, now);
    }

    public void End(long ticket, byte state)
    {
        if (_data == null || ticket <= 0)
            return;
        var off = Offset(ticket, false);
        if (Word(off) != ticket)
            return;
        var us = Stopwatch.GetElapsedTime(Word(off + 48)).Ticks / 10;
        Volatile.Write(ref Word(off + 40), (us << 8) | state);
        if (state is 2 or 3)
        {
            var user = new Guid(new ReadOnlySpan<byte>(_data + off + 16, 16));
            Write(user, state == 2 ? "parse_failed" : "handler_failed", 0, 6, Now);
        }
    }

    public void Event(Guid user, string label, byte state)
    {
        var now = Now;
        if (_data != null && _accounts.TryGetValue(user, out var item) && Active(item, now))
            Write(user, label, 0, state, now);
    }

    public void Dispose()
    {
        if (_data == null)
            return;
        Volatile.Write(ref Word(56), Now);
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _data = null;
        _view.Dispose();
    }
}
