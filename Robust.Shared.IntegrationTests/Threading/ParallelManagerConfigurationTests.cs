using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Threading;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Threading;

[TestFixture, NonParallelizable]
public sealed class ParallelManagerConfigurationTests
{
    private class RecordingJob(int count) : IParallelBulkRobustJob
    {
        public int BatchSize => 3;
        public int MinimumBatchParallel => 1;
        public readonly int[] Visits = new int[count];
        public readonly int[] Threads = new int[count];

        public void ExecuteRange(int startIndex, int endIndex)
        {
            for (var i = startIndex; i < endIndex; i++)
            {
                Threads[i] = Environment.CurrentManagedThreadId;
                Interlocked.Increment(ref Visits[i]);
            }
        }
    }

    private sealed class JoiningJob(int count) : RecordingJob(count), IParallelJobWithCaller;

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(9)]
    [TestCase(11)]
    public void ProcessNowJoinsOnlyTheLastBatch(int count)
    {
        var manager = CreateManager();
        var caller = Environment.CurrentManagedThreadId;
        // Reuse the tracker across different jobs, including a partial final batch.
        for (var pass = 0; pass < 3; pass++)
        {
            var job = new JoiningJob(count);
            manager.ProcessNow(job, count);
            var last = (count - 1) / job.BatchSize * job.BatchSize;
            for (var i = 0; i < count; i++)
            {
                Assert.That(job.Visits[i], Is.EqualTo(1));
                Assert.That(job.Threads[i] == caller, Is.EqualTo(i >= last));
            }
        }
    }

    [Test]
    public void AsynchronousAndOrdinaryJobsKeepAllParallelBatchesOnWorkers()
    {
        var manager = CreateManager();
        var caller = Environment.CurrentManagedThreadId;
        var ordinary = new RecordingJob(8);
        manager.ProcessNow(ordinary, ordinary.Visits.Length);
        Assert.That(ordinary.Visits, Is.All.EqualTo(1));
        Assert.That(ordinary.Threads, Has.None.EqualTo(caller));

        var asyncJob = new JoiningJob(8);
        var handle = manager.Process(asyncJob, asyncJob.Visits.Length);
        Assert.That(handle.WaitOne(TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(asyncJob.Visits, Is.All.EqualTo(1));
        Assert.That(asyncJob.Threads, Has.None.EqualTo(caller));
    }

    private static IParallelManager CreateManager()
    {
        var simulation = RobustServerSimulation.NewSimulation().InitializeInstance();
        var parallel = new ParallelManager();
        simulation.Collection.InjectDependencies(parallel, oneOff: true);
        parallel.Initialize();
        return parallel;
    }

    [Test]
    public void ConfiguringParallelismPreservesTheGlobalThreadPool()
    {
        ThreadPool.GetMinThreads(out var minWorkers, out var minIo);
        ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
        try
        {
            var simulation = RobustServerSimulation.NewSimulation().InitializeInstance();
            var cfg = simulation.Resolve<IConfigurationManager>();
            // The simulation normally substitutes a serial TestingParallelManager.
            var parallel = new ParallelManager();
            simulation.Collection.InjectDependencies(parallel, oneOff: true);
            parallel.Initialize();
            var changes = new List<int>();
            parallel.ParallelCountChanged += () => changes.Add(parallel.ParallelProcessCount);

            cfg.SetCVar(CVars.ThreadParallelCount, 0);
            Assert.That(parallel.ParallelProcessCount, Is.EqualTo(Environment.ProcessorCount));
            AssertThreadPool();

            cfg.SetCVar(CVars.ThreadParallelCount, 1);
            Assert.That(parallel.ParallelProcessCount, Is.EqualTo(1));
            AssertThreadPool();
            var beforeSame = changes.Count;
            cfg.SetCVar(CVars.ThreadParallelCount, 1);
            Assert.That(changes.Count, Is.EqualTo(beforeSame));

            cfg.SetCVar(CVars.ThreadParallelCount, 12);
            Assert.That(parallel.ParallelProcessCount, Is.EqualTo(12));
            Assert.That(changes[^1], Is.EqualTo(12));
            AssertThreadPool();

            cfg.SetCVar(CVars.ThreadParallelCount, -1);
            Assert.That(parallel.ParallelProcessCount, Is.EqualTo(1));
            Assert.That(changes[^1], Is.EqualTo(1));
            AssertThreadPool();
        }
        finally
        {
            // Restore process-wide settings even when exercising the old implementation.
            ThreadPool.SetMaxThreads(maxWorkers, maxIo);
            ThreadPool.SetMinThreads(minWorkers, minIo);
        }

        void AssertThreadPool()
        {
            ThreadPool.GetMinThreads(out var actualMin, out var actualMinIo);
            ThreadPool.GetMaxThreads(out var actualMax, out var actualMaxIo);
            Assert.Multiple(() =>
            {
                Assert.That(actualMin, Is.EqualTo(minWorkers));
                Assert.That(actualMinIo, Is.EqualTo(minIo));
                Assert.That(actualMax, Is.EqualTo(maxWorkers));
                Assert.That(actualMaxIo, Is.EqualTo(maxIo));
            });
        }
    }
}
