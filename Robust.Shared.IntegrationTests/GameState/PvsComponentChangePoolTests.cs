using System;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Threading;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;
using Robust.Shared.Serialization;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsComponentChangePoolTests
{
    [TestCase(256)]
    [TestCase(1024)]
    [TestCase(2048)]
    public void CacheRemainsBoundedAndReturnsClearedDistinctLists(int limit)
    {
        RunOnFreshThread(() =>
        {
            var pool = new PvsComponentChangePool(limit);
            var lists = new List<ComponentChange>[limit * 3 + 1024];
            var unique = new HashSet<List<ComponentChange>>(ReferenceEqualityComparer.Instance);
            for (var round = 0; round < 3; round++)
            {
                unique.Clear();
                for (var i = 0; i < lists.Length; i++)
                {
                    var list = lists[i] = pool.Get();
                    Assert.That(list, Is.Empty);
                    Assert.That(unique.Add(list), Is.True, "A rented list cannot be handed to two states.");
                    list.Add(new ComponentChange(1, new TestState(), GameTick.Zero));
                }
                foreach (var list in lists) pool.Return(list);
                Assert.That(pool.CurrentThreadCacheCount, Is.EqualTo(limit));
                foreach (var list in lists) Assert.That(list, Is.Empty, "Returned lists must release state references.");
            }
        });
    }

    [Test]
    public void DenseRecipientBatchReusesStorageInsteadOfAllocatingEveryFrame()
    {
        var old = Measure(256);
        var larger = Measure(1024);
        TestContext.Out.WriteLine($"PVS list cache: 256={old.Bytes} bytes/{old.Ms:F3} ms; 1024={larger.Bytes} bytes/{larger.Ms:F3} ms; batch=1668, frames=12");
        Assert.That(old.Bytes, Is.GreaterThan(0));
        Assert.That(larger.Bytes, Is.LessThan(old.Bytes / 4), "Dense batches should retain and reuse their bounded storage.");
    }

    private static (long Bytes, double Ms) Measure(int limit)
    {
        (long Bytes, double Ms) result = default;
        RunOnFreshThread(() =>
        {
            var pool = new PvsComponentChangePool(limit);
            var lists = new List<ComponentChange>[1668];
            void Frame()
            {
                for (var i = 0; i < lists.Length; i++)
                {
                    var list = lists[i] = pool.Get();
                    list.EnsureCapacity(4);
                    list.Add(new ComponentChange(1, null, GameTick.Zero));
                }
                foreach (var list in lists) pool.Return(list);
            }
            for (var i = 0; i < 4; i++) Frame();
            var watch = Stopwatch.StartNew();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 12; i++) Frame();
            result = (GC.GetAllocatedBytesForCurrentThread() - before, watch.Elapsed.TotalMilliseconds);
        });
        return result;
    }

    [Test]
    public void ConcurrentDenseRecipientsDoNotOverflowEveryWorkersLocalStorage()
    {
        var old = MeasureConcurrent(1024);
        var larger = MeasureConcurrent(2048);
        TestContext.Out.WriteLine($"Concurrent PVS lists: 1024={old} bytes; 2048={larger} bytes; workers=12, batch=1668, frames=12");
        Assert.That(old, Is.GreaterThan(0));
        Assert.That(larger, Is.LessThan(old / 4));
    }

    private static long MeasureConcurrent(int limit)
    {
        const int workers = 12;
        var pool = new PvsComponentChangePool(limit);
        using var barrier = new Barrier(workers);
        var threads = new Thread[workers];
        var bytes = new long[workers];
        var failures = new Exception?[workers];
        for (var worker = 0; worker < workers; worker++)
        {
            var index = worker;
            threads[worker] = new Thread(() =>
            {
                try
                {
                    var lists = new List<ComponentChange>[1668];
                    for (var frame = 0; frame < 16; frame++)
                    {
                        if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30))) throw new TimeoutException("PVS worker barrier timed out.");
                        var before = GC.GetAllocatedBytesForCurrentThread();
                        for (var i = 0; i < lists.Length; i++)
                        {
                            var list = lists[i] = pool.Get();
                            list.EnsureCapacity(4);
                            list.Add(new ComponentChange(1, null, GameTick.Zero));
                        }
                        // All recipients hold their lists at once, as in state construction.
                        if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30))) throw new TimeoutException("PVS worker barrier timed out.");
                        foreach (var list in lists) pool.Return(list);
                        if (frame >= 4) bytes[index] += GC.GetAllocatedBytesForCurrentThread() - before;
                    }
                }
                catch (Exception exception) { failures[index] = exception; }
            });
            threads[worker].Start();
        }
        foreach (var thread in threads) Assert.That(thread.Join(TimeSpan.FromSeconds(60)), Is.True);
        foreach (var failure in failures)
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        long total = 0;
        foreach (var allocated in bytes) total += allocated;
        return total;
    }

    private static void RunOnFreshThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.Start();
        Assert.That(thread.Join(TimeSpan.FromSeconds(30)), Is.True);
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Serializable, NetSerializable]
    private sealed class TestState : ComponentState;
}
