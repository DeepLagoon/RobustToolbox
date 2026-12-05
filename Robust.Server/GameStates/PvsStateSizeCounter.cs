using System;
using System.IO;
using System.Text;
using NetSerializer;
using Robust.Shared.GameObjects;
using Robust.Shared.Serialization;

namespace Robust.Server.GameStates;

/// <summary>Counts the native codec's exact entry size without materializing a second payload.</summary>
internal sealed class PvsStateSizeCounter : Stream, ISerializationByteCounter
{
    [ThreadStatic] private static PvsStateSizeCounter? _cached;
    private bool _active;
    private long _position;
    private long _length;

    internal static long Measure(IRobustSerializer serializer, EntityState state)
    {
        var counter = _cached ??= new PvsStateSizeCounter();
        // Reentrant measurement must not overwrite an outer serialization's cursor.
        if (counter._active) counter = new PvsStateSizeCounter();
        counter._active = true;
        try
        {
            if (serializer is IRobustSerializerInternal native)
                native.SerializeDirectUntracked(counter, state);
            else
                serializer.SerializeDirect(counter, state);
            return counter.Length;
        }
        finally
        {
            counter._active = false;
            counter._position = counter._length = 0;
        }
    }

    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => true;
    public override long Length => _length;
    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Advance(count);
    }

    public override void Write(ReadOnlySpan<byte> buffer) => Advance(buffer.Length);
    public override void WriteByte(byte value) => Advance(1);
    void ISerializationByteCounter.CountUtf8String(string value)
    {
        // Preserve the native string headers exactly. The mapped-string writer
        // already handles null/mapped values before reaching this count-only path.
        if (value.Length == 0)
        {
            Primitives.WritePrimitive(this, 1u);
            return;
        }
        var bytes = Encoding.UTF8.GetByteCount(value);
        Primitives.WritePrimitive(this, (uint) bytes + 1);
        Primitives.WritePrimitive(this, (uint) value.Length);
        Advance(bytes);
    }

    private void Advance(int count)
    {
        var end = checked(_position + count);
        _position = end;
        _length = Math.Max(_length, end);
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(_position + offset),
            SeekOrigin.End => checked(_length + offset),
            _ => throw new ArgumentException("Invalid seek origin.", nameof(origin))
        };
        if (target < 0) throw new IOException("Cannot seek before the beginning of a stream.");
        Position = target;
        return target;
    }

    public override void SetLength(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        _length = value;
        if (_position > value) _position = value;
    }

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
