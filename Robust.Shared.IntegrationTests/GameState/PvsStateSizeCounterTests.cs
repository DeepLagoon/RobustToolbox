using System.IO;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Numerics;
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Robust.Shared.Physics.Components;
using Robust.Shared.Utility;
using Robust.Shared.Maths;
using NetworkGameState = Robust.Shared.GameStates.GameState;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture, NonParallelizable]
internal sealed class PvsStateSizeCounterTests : OurRobustUnitTest
{
    private IRobustSerializer _serializer = null!;

    [OneTimeSetUp]
    public void InitializeSerializer()
    {
        _serializer = IoCManager.Resolve<IRobustSerializer>();
        _serializer.Initialize();
        IoCManager.Resolve<IRobustMappedStringSerializer>().LockStrings();
    }

    [TestCase(0)]
    [TestCase(257)]
    [TestCase(262144)]
    public void NativeStateSizesMatchMaterializedPayloads(int textLength)
    {
        var state = State(textLength);
        using var payload = new MemoryStream();
        _serializer.SerializeDirect(payload, state);
        var before = payload.ToArray();
        for (var i = 0; i < 3; i++)
            Assert.That(PvsStateSizeCounter.Measure(_serializer, state), Is.EqualTo(payload.Length));
        using var after = new MemoryStream();
        _serializer.SerializeDirect(after, state);
        Assert.That(after.ToArray(), Is.EqualTo(before), "Sizing must not alter the later packet or its state.");
        after.Position = 0;
        _serializer.DeserializeDirect(after, out EntityState read);
        Assert.That(read.NetEntity, Is.EqualTo(state.NetEntity));
    }

    [Test]
    public void DryRunDoesNotCountAsAnotherTransmittedPayload()
    {
        var stats = (IRobustSerializerInternal)_serializer;
        var state = State(257);
        using var payload = new MemoryStream();
        _serializer.SerializeDirect(payload, state);
        var objects = stats.ObjectsSerialized;
        var bytes = stats.BytesSerialized;
        Parallel.For(0, 120, _ =>
            Assert.That(PvsStateSizeCounter.Measure(_serializer, state), Is.EqualTo(payload.Length)));
        Assert.That(stats.ObjectsSerialized, Is.EqualTo(objects));
        Assert.That(stats.BytesSerialized, Is.EqualTo(bytes));
        using var next = new MemoryStream();
        _serializer.SerializeDirect(next, state);
        Assert.That(next.ToArray(), Is.EqualTo(payload.ToArray()));
        Assert.That(stats.ObjectsSerialized, Is.EqualTo(objects + 1));
        Assert.That(stats.BytesSerialized, Is.EqualTo(bytes + next.Length));
    }

    [Test]
    public void CounterSupportsSeekBackpatchAndSparseWrites()
    {
        using var expected = new MemoryStream();
        using var counter = new PvsStateSizeCounter();
        foreach (var stream in new Stream[] { expected, counter })
        {
            stream.Write(new byte[10], 2, 7);
            stream.Seek(2, SeekOrigin.Begin);
            stream.WriteByte(123);
            stream.Seek(6, SeekOrigin.End);
            stream.Write(new byte[4].AsSpan());
            stream.SetLength(8);
            stream.Position = 20;
            stream.Write(ReadOnlySpan<byte>.Empty);
        }
        Assert.Multiple(() =>
        {
            Assert.That(counter.Length, Is.EqualTo(expected.Length));
            Assert.That(counter.Position, Is.EqualTo(expected.Position));
        });
    }

    [Test]
    public void ReentrantMeasurementAndFailureDoNotPoisonTheWorkerCounter()
    {
        var nestedState = State(123);
        using var expected = new MemoryStream();
        _serializer.SerializeDirect(expected, nestedState);
        var nestedSize = expected.Length;
        var recursive = new Mock<IRobustSerializer>();
        recursive.Setup(s => s.SerializeDirect(It.IsAny<Stream>(), It.IsAny<EntityState>()))
            .Callback<Stream, EntityState>((stream, _) =>
            {
                stream.WriteByte(1);
                Assert.That(PvsStateSizeCounter.Measure(_serializer, nestedState), Is.EqualTo(nestedSize));
                stream.Write(new byte[20].AsSpan());
            });
        Assert.That(PvsStateSizeCounter.Measure(recursive.Object, nestedState), Is.EqualTo(21));

        var failing = new Mock<IRobustSerializer>();
        failing.Setup(s => s.SerializeDirect(It.IsAny<Stream>(), It.IsAny<EntityState>()))
            .Callback<Stream, EntityState>((stream, _) =>
            {
                stream.WriteByte(1);
                throw new InvalidDataException("Test serializer failure.");
            });
        Assert.Throws<InvalidDataException>(() => PvsStateSizeCounter.Measure(failing.Object, nestedState));
        Assert.That(PvsStateSizeCounter.Measure(_serializer, nestedState), Is.EqualTo(nestedSize));
    }

    private static EntityState State(int textLength) => new(new NetEntity(123),
        new List<ComponentChange>
        {
            new(1, new MetaDataComponentState("Югра 🚀", new string('Ж', textLength), null, TimeSpan.FromSeconds(3)), new GameTick(3)),
        }, new GameTick(4), new HashSet<ushort> { 1, 2, 300 });

    [TestCase(128, true)]
    [TestCase(1024, false)]
    [Explicit("Manual compression tradeoff with synthetic native states; not live network traffic.")]
    public void ProfileStateCompressionTradeoff(int entities, bool delta)
    {
        var states = new List<EntityState>();
        var random = new Random(42);
        for (var i = 0; i < entities; i++)
        {
            var position = new Vector2(random.Next(256) + .25f, random.Next(256) + .5f);
            var velocity = new Vector2((float)random.NextDouble(), (float)random.NextDouble());
            var components = new List<ComponentChange>();
            if (delta)
            {
                components.Add(new(1, new TransformComponentDeltaState
                {
                    ChangedFields = 1UL << SharedTransformSystem.TransformLocalPositionIndex,
                    LocalPosition = position,
                }, new GameTick(4)));
                components.Add(new(2, new PhysicsComponentDeltaState
                {
                    ChangedFields = 1UL << PhysicsComponentDeltaState.LinearVelocityIndex,
                    LinearVelocity = velocity,
                }, new GameTick(4)));
            }
            else
            {
                components.Add(new(1, new TransformComponentState(position, Angle.Zero, new NetEntity(1), false, false), new GameTick(4)));
                components.Add(new(2, new PhysicsComponentState { LinearVelocity = velocity, SleepingAllowed = true }, new GameTick(4)));
                components.Add(new(3, new MetaDataComponentState("Industrial equipment " + i, "A piece of shuttle equipment.", "machine", null), new GameTick(4)));
            }
            states.Add(new EntityState(new NetEntity(i + 10), components, new GameTick(4)));
        }

        var state = new NetworkGameState(delta ? new GameTick(3) : GameTick.Zero, new GameTick(4), 0,
            states, Array.Empty<Robust.Shared.GameStates.SessionState>(), Array.Empty<NetEntity>());
        using var stream = new MemoryStream();
        _serializer.SerializeDirect(stream, state);
        var raw = stream.ToArray();
        var buffer = new byte[ZStd.CompressBound(raw.Length)];
        var contexts = new[] { new ZStdCompressionContext(), new ZStdCompressionContext(), new ZStdCompressionContext() };
        var levels = new[] { 3, 1, -1 };
        try
        {
            var setParameter = typeof(ZStdCompressionContext).GetMethod(nameof(ZStdCompressionContext.SetParameter))!;
            var compressionLevelParameter = Enum.Parse(setParameter.GetParameters()[0].ParameterType, "ZSTD_c_compressionLevel");
            for (var i = 0; i < contexts.Length; i++)
            {
                setParameter.Invoke(contexts[i], new[] { compressionLevelParameter, (object)levels[i] });
                var length = contexts[i].Compress2(buffer, raw);
                using var compressed = new MemoryStream(buffer, 0, length, false);
                using var decompressor = new ZStdDecompressStream(compressed);
                using var decoded = new MemoryStream();
                decompressor.CopyTo(decoded);
                Assert.That(decoded.ToArray(), Is.EqualTo(raw));
            }
            for (var pass = 0; pass < 4; pass++)
            foreach (var index in new[] { 0, 1, 2, 2, 1, 0 })
            {
                var watch = Stopwatch.StartNew();
                var length = 0;
                for (var i = 0; i < 256; i++) length = contexts[index].Compress2(buffer, raw);
                watch.Stop();
                TestContext.Out.WriteLine($"PVS_COMPRESSION_PROFILE entities={entities} delta={delta} pass={pass} level={levels[index]} iterations=256 elapsed_ms={watch.Elapsed.TotalMilliseconds:F4} raw_bytes={raw.Length} compressed_bytes={length}");
            }
        }
        finally { foreach (var context in contexts) context.Dispose(); }
    }

    [TestCase(0)]
    [TestCase(65536)]
    [Explicit("Manual exact native size-only profile; not a whole-PVS or TPS benchmark.")]
    public void ProfileSizeCounting(int textLength)
    {
        var state = State(textLength);
        long expected = -1;
        for (var pass = 0; pass < 12; pass++)
        {
            var counting = (pass & 3) is 1 or 2;
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var watch = Stopwatch.StartNew();
            long length = 0;
            for (var i = 0; i < 512; i++)
            {
                if (counting) length = PvsStateSizeCounter.Measure(_serializer, state);
                else
                {
                    using var output = RobustMemoryManager.GetMemoryStream();
                    _serializer.SerializeDirect(output, state);
                    length = output.Length;
                }
            }
            watch.Stop();
            if (expected == -1) expected = length;
            Assert.That(length, Is.EqualTo(expected));
            TestContext.Out.WriteLine($"PVS_SIZING_PROFILE text_length={textLength} pass={pass} counting={counting} elapsed_ms={watch.Elapsed.TotalMilliseconds:F4} allocated={GC.GetAllocatedBytesForCurrentThread() - allocated} bytes={length}");
        }
    }
}
