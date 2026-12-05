using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Physics.Components;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture, NonParallelizable]
internal sealed class PvsStringSizeCounterTests : OurRobustUnitTest
{
    private IRobustSerializer _serializer = null!;
    private const string Mapped = "pvs_size_counter_known_mapped_string";

    [OneTimeSetUp]
    public void InitializeSerializer()
    {
        _serializer = IoCManager.Resolve<IRobustSerializer>();
        _serializer.Initialize();
        var strings = IoCManager.Resolve<IRobustMappedStringSerializer>();
        // This fixture's network manager is a client. Populate the dictionary
        // directly, just as a received server mapping would do before locking.
        var dict = typeof(RobustMappedStringSerializer).GetField("_dict", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(strings)!;
        dict.GetType().GetProperty("Locked")!.SetValue(dict, false);
        dict.GetType().GetMethod("AddString")!.Invoke(dict, [Mapped]);
        strings.LockStrings();
    }

    private static EntityState State(string? text) => new(new NetEntity(20000123),
        new List<ComponentChange>
        {
            new(1, new MetaDataComponentState(text, null, null, null), new GameTick(2400000)),
            new(2, new TransformComponentState(new Vector2(23, 45), default, new NetEntity(20000100), false, false), new GameTick(2400000)),
            new(3, new PhysicsComponentState { LinearVelocity = new Vector2(.5f, .25f) }, new GameTick(2400000)),
        }, new GameTick(2400000), new HashSet<ushort> { 1, 2, 3 });

    private static IEnumerable<string?> Texts()
    {
        yield return null;
        yield return "";
        yield return Mapped;
        yield return "Equipment";
        yield return "Оборудование 🚀";
        yield return "\ud800";
        yield return "\udc00x\ud800";
        foreach (var size in new[] { 63, 64, 127, 128, 511, 512, 1023, 1024, 16383, 16384, 131072 })
            yield return new string('Ж', size) + "🚀";
    }

    [TestCaseSource(nameof(Texts))]
    public void CountIsExactWithoutChangingPayloads(string? text)
    {
        var state = State(text);
        using var wire = new MemoryStream();
        _serializer.SerializeDirect(wire, state);
        var before = wire.ToArray();
        var stats = (IRobustSerializerInternal)_serializer;
        var objects = stats.ObjectsSerialized;
        var bytes = stats.BytesSerialized;
        for (var i = 0; i < 3; i++)
            Assert.That(PvsStateSizeCounter.Measure(_serializer, state), Is.EqualTo(before.Length));
        Assert.That(stats.ObjectsSerialized, Is.EqualTo(objects));
        Assert.That(stats.BytesSerialized, Is.EqualTo(bytes));
        wire.Position = 0; wire.SetLength(0);
        _serializer.SerializeDirect(wire, state);
        Assert.That(wire.ToArray(), Is.EqualTo(before));
    }

    [Test]
    public void OnlyUnmappedNonemptyStringsSkipEncoding()
    {
        foreach (var text in new[] { null, "", Mapped, "Игрок 🚀" })
        {
            using var sink = new CountingProbe();
            ((IRobustSerializerInternal)_serializer).SerializeDirectUntracked(sink, State(text));
            Assert.That(sink.SkippedBytes, Is.EqualTo(text == "Игрок 🚀" ? Encoding.UTF8.GetByteCount(text) : 0));
        }
        // Keep invalid UTF-16 values inside the test instead of passing them
        // through the test adapter's UTF-8 argument/name transport.
        foreach (var text in new[] { "\ud800", "\udc00x\ud800", "x\ud83d\ude80\udc00" })
        {
            using var wire = new MemoryStream();
            var state = State(text);
            _serializer.SerializeDirect(wire, state);
            Assert.That(PvsStateSizeCounter.Measure(_serializer, state), Is.EqualTo(wire.Length));
        }
    }

    [TestCase(0)]
    [TestCase(257)]
    [TestCase(131072)]
    public void ShortNativeSizeCounterCpuComparison(int textLength)
    {
        var state = State(new string('Ж', textLength));
        var iterations = Math.Clamp(1048576 / Math.Max(1, textLength), 32, 8192);
        using var wire = new MemoryStream();
        _serializer.SerializeDirect(wire, state);
        double Measure(bool optimized)
        {
            var start = Stopwatch.GetTimestamp();
            long total = 0;
            for (var i = 0; i < iterations; i++)
                total += optimized ? PvsStateSizeCounter.Measure(_serializer, state) : ReferenceStringSizeCounter.Measure(_serializer, state);
            Assert.That(total, Is.EqualTo(wire.Length * iterations));
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Measure(false); Measure(true);
        var old = new double[7]; var current = new double[7];
        for (var i = 0; i < 7; i++)
        {
            if ((i & 1) == 0) { old[i] = Measure(false); current[i] = Measure(true); }
            else { current[i] = Measure(true); old[i] = Measure(false); }
        }
        Array.Sort(old); Array.Sort(current);
        TestContext.Out.WriteLine($"PVS_STRING_SIZE text={textLength}; entities={iterations}; old_ms={old[3]:F4}; current_ms={current[3]:F4}; bytes={wire.Length}");
        if (textLength == 0)
            TestContext.Out.WriteLine("Empty-string comparison uses different stream types in different assemblies. Attribute a regression only with a same-server-counter codec ablation; this cross-type control alone is not causal evidence.");
    }

    private sealed class CountingProbe : Stream, ISerializationByteCounter
    {
        private long _position;
        public long SkippedBytes;
        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => true;
        public override long Length => _position;
        public override long Position { get => _position; set => _position = value; }
        public void CountUtf8String(string value)
        {
            if (value.Length == 0) { NetSerializer.Primitives.WritePrimitive(this, 1u); return; }
            var bytes = Encoding.UTF8.GetByteCount(value);
            NetSerializer.Primitives.WritePrimitive(this, (uint) bytes + 1);
            NetSerializer.Primitives.WritePrimitive(this, (uint) value.Length);
            _position += bytes; SkippedBytes += bytes;
        }
        public override void WriteByte(byte value) => _position++;
        public override void Write(byte[] buffer, int offset, int count) => _position += count;
        public override void Write(ReadOnlySpan<byte> buffer) => _position += buffer.Length;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

// Previous native counting path, deliberately not a count-only sink.
/// <summary>Counts the native codec's exact entry size without materializing a second payload.</summary>
internal sealed class ReferenceStringSizeCounter : Stream
{
    [ThreadStatic] private static ReferenceStringSizeCounter? _cached;
    private bool _active;
    private long _position;
    private long _length;

    internal static long Measure(IRobustSerializer serializer, EntityState state)
    {
        var counter = _cached ??= new ReferenceStringSizeCounter();
        // Reentrant measurement must not overwrite an outer serialization's cursor.
        if (counter._active) counter = new ReferenceStringSizeCounter();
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
