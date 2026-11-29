using System.Collections.Generic;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.ObjectPool;
using Robust.Server.GameStates;
using Robust.Shared.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Utility;

namespace Robust.Benchmarks.Networking;

[MemoryDiagnoser]
public class PvsComponentPoolBenchmark
{
    private readonly ObjectPool<List<ComponentChange>> _shared =
        new DefaultObjectPool<List<ComponentChange>>(new ListPolicy<ComponentChange>(), 1024);
    private readonly PvsComponentChangePool _local = new();
    [Params(1, 6, 12)] public int Workers;
    [Params(32, 256)] public int StatesPerPacket;

    [Benchmark(Baseline = true)] public void SharedPool() => Run(false);
    [Benchmark] public void WorkerCache() => Run(true);

    private void Run(bool local)
    {
        Parallel.For(0, Workers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, _ =>
        {
            var lists = new List<ComponentChange>[StatesPerPacket];
            for (var packet = 0; packet < 64; packet++)
            {
                for (var i = 0; i < lists.Length; i++)
                {
                    var list = local ? _local.Get() : _shared.Get();
                    list.EnsureCapacity(32);
                    list.Add(default);
                    lists[i] = list;
                }
                foreach (var list in lists)
                    if (local) _local.Return(list); else _shared.Return(list);
            }
        });
    }
}
