using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Threading;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Threading;

[TestFixture, NonParallelizable]
public sealed class ParallelManagerConfigurationTests
{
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
