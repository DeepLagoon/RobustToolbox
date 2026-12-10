using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Physics.Components;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Robust.Shared.Maths;
using Stopwatch = System.Diagnostics.Stopwatch;
using NetworkGameState = Robust.Shared.GameStates.GameState;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture, NonParallelizable]
internal sealed class PvsWriteBufferTests : OurRobustUnitTest
{
    private IRobustSerializer _serializer = null!;

    [OneTimeSetUp]
    public void InitializeSerializer()
    {
        _serializer = IoCManager.Resolve<IRobustSerializer>();
        _serializer.Initialize();
        IoCManager.Resolve<IRobustMappedStringSerializer>().LockStrings();
    }

    private static NetworkGameState Packet(int count, bool delta)
    {
        var entities = new List<EntityState>();
        for (var i = 0; i < count; i++)
        {
            var tick = new GameTick(2400000u + (uint)i);
            var changes = delta ? new List<ComponentChange>
            {
                new(2, new TransformComponentDeltaState
                {
                    ChangedFields = 1UL << SharedTransformSystem.TransformLocalPositionIndex,
                    LocalPosition = new Vector2(i + .25f, i - .5f),
                }, tick),
                new(7, new PhysicsComponentDeltaState
                {
                    ChangedFields = 1UL << PhysicsComponentDeltaState.LinearVelocityIndex,
                    LinearVelocity = new Vector2(.5f, .25f),
                }, tick),
            } : new List<ComponentChange>
            {
                new(2, new TransformComponentState(new Vector2(i + .25f, i - .5f), Angle.Zero, new NetEntity(19500000), false, false), tick),
                new(7, new PhysicsComponentState { LinearVelocity = new Vector2(.5f, .25f), SleepingAllowed = true }, tick),
                new(1, new MetaDataComponentState("Оборудование 🚀 " + i, "Full visibility entry: " + new string('Ж', 32), "machine", null), tick),
            };
            entities.Add(new EntityState(new NetEntity(20000000 + i), changes, tick));
        }
        return new(delta ? new GameTick(2400000) : GameTick.Zero, new GameTick(2400300), 1234567, entities,
            Array.Empty<SessionState>(), new[] { new NetEntity(19999999) });
    }

    [TestCase(1, false)]
    [TestCase(32, false)]
    [TestCase(256, false)]
    [TestCase(1, true)]
    [TestCase(32, true)]
    [TestCase(256, true)]
    public void VisibilityPayloadIsIdenticalAndCpuIsMeasured(int count, bool delta)
    {
        var state = Packet(count, delta);
        var iterations = Math.Clamp(16384 / count, 64, 4096);
        byte[] Bytes(bool buffered)
        {
            using var stream = RobustMemoryManager.GetMemoryStream();
            if (buffered)
            {
                using var buffer = PvsWriteBuffer.Rent(stream);
                _serializer.SerializeDirect(buffer, state);
                buffer.Flush();
            }
            else _serializer.SerializeDirect(stream, state);
            var bytes = new byte[checked((int)stream.Length)];
            stream.Position = 0;
            stream.ReadExactly(bytes);
            return bytes;
        }
        var expected = Bytes(false);
        Assert.That(Bytes(true), Is.EqualTo(expected));
        using (var read = new MemoryStream(Bytes(true)))
        {
            _serializer.DeserializeDirect(read, out NetworkGameState decoded);
            Assert.That(decoded.EntityStates.Value!.Count, Is.EqualTo(count));
            Assert.That(decoded.EntityStates.Value.First().NetEntity, Is.EqualTo(state.EntityStates.Value!.First().NetEntity));
        }
        double Measure(bool buffered)
        {
            using var stream = RobustMemoryManager.GetMemoryStream();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < iterations; i++)
            {
                stream.Position = 0; stream.SetLength(0);
                if (buffered)
                {
                    using var buffer = PvsWriteBuffer.Rent(stream);
                    _serializer.SerializeDirect(buffer, state); buffer.Flush();
                }
                else _serializer.SerializeDirect(stream, state);
            }
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Measure(false); Measure(true);
        var direct = new double[7]; var batch = new double[7];
        for (var n = 0; n < 7; n++)
        {
            if ((n & 1) == 0) { direct[n] = Measure(false); batch[n] = Measure(true); }
            else { batch[n] = Measure(true); direct[n] = Measure(false); }
        }
        Array.Sort(direct); Array.Sort(batch);
        TestContext.Out.WriteLine($"PVS_FULL_SERIALIZE entities={count}; delta={delta}; batches={iterations}; bytes={expected.Length}; " +
            $"direct_ms={direct[3]:F4}; buffered_ms={batch[3]:F4}; sha256={Convert.ToHexString(SHA256.HashData(expected))}");
    }

    [Test]
    public void LargeWritesBackpatchesAndSparseWritesMatchMemoryStream()
    {
        using var expected = new MemoryStream();
        using var actual = new MemoryStream();
        using var buffer = PvsWriteBuffer.Rent(actual);
        var data = Enumerable.Range(0, 17000).Select(i => (byte)i).ToArray();
        void Write(Stream stream)
        {
            stream.WriteByte(11);
            stream.Write(data.AsSpan(0, 8191));
            stream.WriteByte(12); // Flush a completely filled buffer.
            stream.Write(data); // Bypass the buffer for a large block.
            stream.Seek(5, SeekOrigin.Begin);
            stream.Write(data.AsSpan(0, 15)); // Backpatch.
            stream.Seek(100000, SeekOrigin.Begin);
            Assert.That(stream.Length, Is.EqualTo(25193), "Seeking alone must not extend length.");
            stream.Write(ReadOnlySpan<byte>.Empty);
            Assert.That(stream.Length, Is.EqualTo(100000));
            stream.WriteByte(42);
            Assert.That(stream.Length, Is.EqualTo(100001));
            stream.SetLength(20000);
        }
        Write(expected);
        Write(buffer);
        buffer.Flush();
        Assert.That(actual.Position, Is.EqualTo(expected.Position));
        Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
    }

    [Test]
    public void ThrowingTargetDoesNotKeepItsReferenceOrPendingBytes()
    {
        using var failing = new ThrowingStream();
        using (var buffer = PvsWriteBuffer.Rent(failing))
        {
            buffer.WriteByte(99);
            Assert.Throws<IOException>(() => buffer.Flush());
        }
        using var next = new MemoryStream();
        using (var buffer = PvsWriteBuffer.Rent(next))
        {
            buffer.WriteByte(7);
            buffer.Flush();
        }
        Assert.That(next.ToArray(), Is.EqualTo(new byte[] { 7 }));
    }

    [Test]
    public void LogicalPositionPreservesSerializerByteStatistics()
    {
        var stats = (IRobustSerializerInternal)_serializer;
        var state = Packet(32, false);
        using var target = RobustMemoryManager.GetMemoryStream();
        using var buffer = PvsWriteBuffer.Rent(target);
        var bytes = stats.BytesSerialized;
        var objects = stats.ObjectsSerialized;
        _serializer.SerializeDirect(buffer, state);
        Assert.That(stats.BytesSerialized - bytes, Is.EqualTo(buffer.Position));
        Assert.That(stats.ObjectsSerialized - objects, Is.EqualTo(1));
        buffer.Flush();
        Assert.That(target.Length, Is.EqualTo(stats.BytesSerialized - bytes));
    }

    [Test]
    public void ParallelRecipientsKeepTheirOwnPayloads()
    {
        var states = Enumerable.Range(1, 16).Select(i => Packet(i, (i & 1) != 0)).ToArray();
        var expected = states.Select(state =>
        {
            using var stream = new MemoryStream();
            _serializer.SerializeDirect(stream, state);
            return stream.ToArray();
        }).ToArray();
        Parallel.For(0, states.Length, i =>
        {
            for (var repeat = 0; repeat < 4; repeat++)
            {
                using var target = new MemoryStream();
                using (var buffer = PvsWriteBuffer.Rent(target))
                {
                    _serializer.SerializeDirect(buffer, states[i]);
                    buffer.Flush();
                }
                Assert.That(target.ToArray(), Is.EqualTo(expected[i]));
            }
        });
    }

    private sealed class ThrowingStream : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("Intentional write failure.");
    }

    [Test]
    public void NestedWritersSeeksAndFailedWritesDoNotReusePendingBytes()
    {
        using var outer = new MemoryStream();
        using (var buffer = PvsWriteBuffer.Rent(outer))
        {
            buffer.WriteByte(1);
            using var inner = new MemoryStream();
            using (var nested = PvsWriteBuffer.Rent(inner)) { nested.WriteByte(2); nested.Flush(); }
            Assert.That(inner.ToArray(), Is.EqualTo(new byte[] { 2 }));
            buffer.Seek(0, SeekOrigin.Begin);
            buffer.Write(new byte[] { 3, 4 });
            Assert.That(buffer.Position, Is.EqualTo(2)); Assert.That(buffer.Length, Is.EqualTo(2));
            buffer.Flush();
        }
        Assert.That(outer.ToArray(), Is.EqualTo(new byte[] { 3, 4 }));
        using var discarded = new MemoryStream();
        using (var partial = PvsWriteBuffer.Rent(discarded)) partial.WriteByte(99);
        Assert.That(discarded.Length, Is.Zero);
        using (var retry = PvsWriteBuffer.Rent(discarded)) { retry.WriteByte(5); retry.Flush(); }
        Assert.That(discarded.ToArray(), Is.EqualTo(new byte[] { 5 }));
    }
}
