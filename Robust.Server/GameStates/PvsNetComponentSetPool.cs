using System;
using System.Collections.Generic;
using Microsoft.Extensions.ObjectPool;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

/// <summary>Empty component-ID storage, local to a worker while full states are built and released.</summary>
internal sealed class PvsNetComponentSetPool
{
    private const int CacheLimit = 256;
    private const int CapacityLimit = 256;
    [ThreadStatic] private static Stack<HashSet<ushort>>? _cache;
    private readonly ObjectPool<HashSet<ushort>> _overflow =
        new DefaultObjectPool<HashSet<ushort>>(new SetPolicy<ushort>(), 1024);

    // Controlled profiles retain the equivalent original shared-pool path.
    internal bool UseThreadCache = true;
    internal int CurrentThreadCacheCount => _cache?.Count ?? 0;

    public HashSet<ushort> Get()
    {
        if (UseThreadCache && _cache is { Count: > 0 } cache)
            return cache.Pop();
        return _overflow.Get();
    }

    public void Return(HashSet<ushort> set)
    {
        if (UseThreadCache && set.EnsureCapacity(0) <= CapacityLimit)
        {
            var cache = _cache ??= new(64);
            if (cache.Count < CacheLimit)
            {
                set.Clear();
                cache.Push(set);
                return;
            }
        }
        _overflow.Return(set);
    }
}
