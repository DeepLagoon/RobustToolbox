using System;
using System.Collections.Generic;
using Microsoft.Extensions.ObjectPool;
using Robust.Shared.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

/// <summary>Bounded worker-local front cache for transient component-change lists.</summary>
internal sealed class PvsComponentChangePool
{
    private const int ThreadCacheLimit = 256;
    private const int ThreadCapacityLimit = 64;
    // Controlled profiles can select the equivalent original shared-pool path.
    internal bool UseThreadCache = true;
    [ThreadStatic] private static Stack<List<ComponentChange>>? _threadCache;
    private readonly ObjectPool<List<ComponentChange>> _overflow =
        new DefaultObjectPool<List<ComponentChange>>(new ListPolicy<ComponentChange>(), 1024);

    public List<ComponentChange> Get()
    {
        if (UseThreadCache && _threadCache is { Count: > 0 } cache)
            return cache.Pop();
        return _overflow.Get();
    }

    public void Return(List<ComponentChange> list)
    {
        // The cache contains only empty storage; no entity/session/state references
        // survive its return, including when a worker is reused by another server.
        if (UseThreadCache && list.Capacity <= ThreadCapacityLimit)
        {
            var cache = _threadCache ??= new(ThreadCacheLimit);
            if (cache.Count < ThreadCacheLimit)
            {
                list.Clear();
                cache.Push(list);
                return;
            }
        }
        _overflow.Return(list);
    }
}
