using System;
using System.IO;

namespace Robust.Server.GameStates;

/// <summary>
/// Coalesces the native codec's small writes before they reach the recyclable
/// payload stream. The byte sequence and logical cursor remain unchanged.
/// One buffer per serialization worker; nested writers cannot borrow an active one.
/// </summary>
internal sealed class PvsWriteBuffer : Stream
{
    private const int Capacity = 8192;
    [ThreadStatic] private static PvsWriteBuffer? _cached;
    private readonly byte[] _buffer = new byte[Capacity];
    private Stream? _target;
    private int _count;

    public static PvsWriteBuffer Rent(Stream target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var writer = _cached ??= new PvsWriteBuffer();
        if (writer._target != null) writer = new PvsWriteBuffer();
        writer._target = target;
        writer._count = 0;
        return writer;
    }

    private Stream Target => _target ?? throw new ObjectDisposedException(nameof(PvsWriteBuffer));
    public override bool CanRead => false;
    public override bool CanWrite => _target?.CanWrite == true;
    public override bool CanSeek => _target?.CanSeek == true;
    public override long Length => _count == 0 ? Target.Length : Math.Max(Target.Length, Position);
    public override long Position
    {
        get => checked(Target.Position + _count);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Flush();
            Target.Position = value;
        }
    }

    public override void WriteByte(byte value)
    {
        if (_count == Capacity) Flush();
        if (_target == null) throw new ObjectDisposedException(nameof(PvsWriteBuffer));
        _buffer[_count++] = value;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        var target = Target;
        if (buffer.IsEmpty)
        {
            // Even a zero-length write can extend a seekable memory stream.
            Flush();
            target.Write(buffer);
            return;
        }
        if (buffer.Length > Capacity - _count)
        {
            Flush();
            if (buffer.Length >= Capacity)
            {
                target.Write(buffer);
                return;
            }
        }
        buffer.CopyTo(_buffer.AsSpan(_count));
        _count += buffer.Length;
    }

    public override void Flush()
    {
        var target = Target;
        if (_count != 0)
        {
            target.Write(_buffer.AsSpan(0, _count));
            _count = 0;
        }
        target.Flush();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        Flush();
        return Target.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        Flush();
        Target.SetLength(value);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // Flush must be explicit, only after successful serialization. Discard a
        // partial write on failure, leave the target owned by the session/caller.
        _count = 0;
        _target = null;
    }
}
