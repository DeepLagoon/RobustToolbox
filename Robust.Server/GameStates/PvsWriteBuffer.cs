using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.IO;

namespace Robust.Server.GameStates;

/// <summary>
/// Coalesces the native codec's small writes before they reach the recyclable
/// payload stream. The byte sequence and logical cursor remain unchanged.
/// One buffer per serialization worker; nested writers cannot borrow an active one.
/// </summary>
internal sealed class PvsWriteBuffer : Stream
{
    internal Robust.Server.Serialization.PvsGridPayload? GridPayload;
    private const int Capacity = 8192;
    [ThreadStatic] private static PvsWriteBuffer? _cached;
    private readonly byte[] _buffer = new byte[Capacity];
    private Stream? _target;
    private RecyclableMemoryStream? _direct;
    private byte[] _writeBuffer;
    private int _start;
    private int _cursor;
    private int _limit;

    private PvsWriteBuffer()
    {
        _writeBuffer = _buffer;
    }

    public static PvsWriteBuffer Rent(Stream target, bool direct = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        var writer = _cached ??= new PvsWriteBuffer();
        if (writer._target != null) writer = new PvsWriteBuffer();
        writer._direct = direct && target is RecyclableMemoryStream stream && stream.Position == stream.Length
            ? stream
            : null;
        writer._target = target;
        writer.ResetBuffer();
        return writer;
    }

    private Stream Target => _target ?? throw new ObjectDisposedException(nameof(PvsWriteBuffer));
    private int Pending => _cursor - _start;
    public override bool CanRead => false;
    public override bool CanWrite => _target?.CanWrite == true;
    public override bool CanSeek => _target?.CanSeek == true;
    public override long Length => _direct != null ? Position : Pending == 0 ? Target.Length : Math.Max(Target.Length, Position);
    public override long Position
    {
        get => checked(Target.Position + Pending);
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            FinishAppendWrites();
            Target.Position = value;
        }
    }

    public override void WriteByte(byte value)
    {
        if (_cursor == _limit)
            Refill();
        _writeBuffer[_cursor++] = value;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Write(buffer.AsSpan(offset, count));
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (buffer.IsEmpty)
        {
            // Even a zero-length write can extend a seekable memory stream.
            Flush();
            Target.Write(buffer);
            return;
        }

        if (buffer.Length > _limit - _cursor)
        {
            WriteSlow(buffer);
            return;
        }

        buffer.CopyTo(_writeBuffer.AsSpan(_cursor));
        _cursor += buffer.Length;
    }

    private void WriteSlow(ReadOnlySpan<byte> buffer)
    {
        if (_direct == null)
        {
            Flush();
            if (buffer.Length >= Capacity)
            {
                Target.Write(buffer);
                return;
            }

            buffer.CopyTo(_buffer);
            _cursor = buffer.Length;
            return;
        }

        do
        {
            if (_cursor == _limit)
                Refill();

            int length = Math.Min(buffer.Length, _limit - _cursor);
            buffer[..length].CopyTo(_writeBuffer.AsSpan(_cursor, length));
            _cursor += length;
            buffer = buffer[length..];
        } while (!buffer.IsEmpty);
    }

    public override void Flush()
    {
        var target = Target;
        Commit();
        target.Flush();
    }

    private void Refill()
    {
        Flush();
        if (_direct is not { } stream)
            return;

        // A larger size hint at the end of a block can cause RMS to allocate
        // a temporary buffer and copy it on Advance.
        if (!MemoryMarshal.TryGetArray<byte>(stream.GetMemory(1), out var block))
        {
            _direct = null;
            ResetBuffer();
            return;
        }

        _writeBuffer = block.Array!;
        _start = _cursor = block.Offset;
        _limit = block.Offset + block.Count;
    }

    private void Commit()
    {
        int count = Pending;
        if (count != 0)
        {
            if (_direct is { } stream)
            {
                // RMS Advance can exceed MaximumStreamCapacity in an already
                // rented block. Validate the logical end before committing it.
                stream.Capacity64 = checked(stream.Position + count);
                stream.Advance(count);
            }
            else
                Target.Write(_buffer.AsSpan(0, count));
        }

        ResetBuffer();
    }

    private void ResetBuffer()
    {
        _writeBuffer = _buffer;
        _start = _cursor = 0;
        _limit = _target == null || _direct != null ? 0 : Capacity;
    }

    private void FinishAppendWrites()
    {
        Flush();
        // Direct writes may modify existing bytes before Advance. Use the
        // original staging behavior after a seek or length change.
        _direct = null;
        ResetBuffer();
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        FinishAppendWrites();
        return Target.Seek(offset, origin);
    }

    public override void SetLength(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        FinishAppendWrites();
        Target.SetLength(value);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // Flush must be explicit, only after successful serialization. Discard a
        // partial write on failure, leave the target owned by the session/caller.
        GridPayload = null;
        _target = null;
        _direct = null;
        ResetBuffer();
    }
}
