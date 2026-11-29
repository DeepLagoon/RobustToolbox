using Microsoft.IO;
using NUnit.Framework;
using Robust.Shared.GameObjects;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture, NonParallelizable]
public sealed class MemoryStreamPoolRetentionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void IdleStorageDoesNotRetainTheWholeConcurrentBurst(bool contiguous)
    {
        var original = new RecyclableMemoryStreamManager(new() { ThrowExceptionOnToArray = true });
        var bounded = RobustMemoryManager.CreateStreamPool();
        const int capacity = 12 * 1024 * 1024;
        const int concurrentStreams = 12;
        foreach (var pool in new[] { original, bounded })
        {
            var active = Enumerable.Range(0, concurrentStreams)
                .Select(_ => pool.GetStream("concurrent-snapshot", capacity, contiguous)).ToArray();
            try
            {
                Assert.That(pool.SmallPoolInUseSize + pool.LargePoolInUseSize,
                    Is.GreaterThanOrEqualTo((long) capacity * concurrentStreams));
            }
            finally { foreach (var stream in active) stream.Dispose(); }
        }
        Assert.Multiple(() =>
        {
            Assert.That(original.SmallPoolFreeSize + original.LargePoolFreeSize,
                Is.GreaterThanOrEqualTo((long) capacity * concurrentStreams));
            Assert.That(bounded.SmallPoolFreeSize, Is.LessThanOrEqualTo(RobustMemoryManager.SmallPoolFreeLimit));
            Assert.That(bounded.LargePoolFreeSize, Is.Zero,
                "Each 12 MiB contiguous buffer exceeds its size class's idle budget.");
            Assert.That(bounded.SmallPoolInUseSize + bounded.LargePoolInUseSize, Is.Zero);
        });
        TestContext.Out.WriteLine($"STREAM_POOL_RETENTION contiguous={contiguous} " +
            $"original_idle_bytes={original.SmallPoolFreeSize + original.LargePoolFreeSize} " +
            $"bounded_idle_bytes={bounded.SmallPoolFreeSize + bounded.LargePoolFreeSize}");
    }

    [Test]
    public void ActiveStreamCanExceedTheIdleCacheBudgetAndPreserveItsPayload()
    {
        var pool = RobustMemoryManager.CreateStreamPool();
        using (var stream = pool.GetStream("large-active-payload"))
        {
            var block = new byte[128 * 1024];
            const int blocks = 513; // More than the entire idle small-buffer budget.
            for (var i = 0; i < blocks; i++)
            {
                Array.Fill(block, (byte) i);
                stream.Write(block);
            }
            Assert.That(stream.Length, Is.EqualTo((long) blocks * block.Length));
            foreach (var i in new[] { 0, 255, 256, 511, 512 })
            {
                stream.Position = (long) i * block.Length;
                stream.ReadExactly(block);
                Assert.That(block.All(value => value == (byte) i), Is.True);
            }
        }
        Assert.That(pool.SmallPoolFreeSize, Is.LessThanOrEqualTo(RobustMemoryManager.SmallPoolFreeLimit));
    }

    [Test]
    public void ReturningOtherStreamsDoesNotInvalidateAnActiveContiguousBuffer()
    {
        var pool = RobustMemoryManager.CreateStreamPool();
        using var active = pool.GetStream("active", 3 * 1024 * 1024, true);
        active.WriteByte(0x5a);
        var alias = active.GetBuffer();
        for (var i = 0; i < 20; i++)
        {
            using var other = pool.GetStream("other", 3 * 1024 * 1024, true);
            other.WriteByte(0x18);
        }
        Assert.That(alias[0], Is.EqualTo(0x5a));
        active.Position = 0;
        Assert.That(active.ReadByte(), Is.EqualTo(0x5a));
    }

    [Test]
    public void DifferentLargeSizeClassesHaveABoundedCombinedIdleCache()
    {
        var pool = RobustMemoryManager.CreateStreamPool();
        long expected = 0;
        for (var size = 1; size <= 16; size++)
        {
            var bytes = size * 1024 * 1024;
            var streams = Enumerable.Range(0, 8).Select(_ => pool.GetStream("size-class", bytes, true)).ToArray();
            foreach (var stream in streams) stream.Dispose();
            expected += RobustMemoryManager.LargePoolFreeLimitPerClass / bytes * bytes;
        }
        Assert.That(pool.LargePoolFreeSize, Is.EqualTo(expected));
        Assert.That(pool.LargePoolInUseSize, Is.Zero);
        Assert.That(expected, Is.EqualTo(56L * 1024 * 1024));
    }
}
