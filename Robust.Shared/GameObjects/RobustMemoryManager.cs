using System;
using System.IO;
using Microsoft.IO;
using Robust.Shared.Utility;

namespace Robust.Shared.GameObjects;

/// <summary>
/// Generic memory manager for engine use.
/// </summary>
internal sealed class RobustMemoryManager
{
    // Let's be real this is a bandaid for pooling bullshit at an engine level and I don't know what
    // good memory management looks like for PVS or the RobustSerializer.

    // These limits apply to idle storage, not to the capacity of an active stream.
    // The library's zero defaults retain the largest concurrent burst indefinitely.
    internal const long SmallPoolFreeLimit = 64L * 1024 * 1024;
    // RMS 3.0.1 applies this independently to each large-buffer size class.
    // With its default 1 MiB classes, the nominal combined large cache is 56 MiB.
    internal const long LargePoolFreeLimitPerClass = 8L * 1024 * 1024;
    private static readonly RecyclableMemoryStreamManager MemStreamManager = CreateStreamPool();

    internal static RecyclableMemoryStreamManager CreateStreamPool() => new(new RecyclableMemoryStreamManager.Options
    {
        ThrowExceptionOnToArray = true,
        MaximumSmallPoolFreeBytes = SmallPoolFreeLimit,
        MaximumLargePoolFreeBytes = LargePoolFreeLimitPerClass,
    });

    internal readonly record struct StreamPoolStatistics(long SmallFreeBytes, long SmallInUseBytes,
        long LargeFreeBytes, long LargeInUseBytes, long SmallFreeBlocks, long LargeFreeBuffers);

    internal static StreamPoolStatistics GetStreamPoolStatistics() => new(
        MemStreamManager.SmallPoolFreeSize, MemStreamManager.SmallPoolInUseSize,
        MemStreamManager.LargePoolFreeSize, MemStreamManager.LargePoolInUseSize,
        MemStreamManager.SmallBlocksFree, MemStreamManager.LargeBuffersFree);

    public RobustMemoryManager()
    {
        MemStreamManager.StreamDoubleDisposed += (sender, args) =>
            throw new InvalidOperationException("Found double disposed stream.");

        MemStreamManager.StreamFinalized += (sender, args) =>
            throw new InvalidOperationException("Stream finalized but not disposed indicating a leak");

        MemStreamManager.StreamOverCapacity += (sender, args) =>
            throw new InvalidOperationException("Stream over memory capacity");
    }

    public static MemoryStream GetMemoryStream()
    {
        var stream = MemStreamManager.GetStream("RobustMemoryManager");
        DebugTools.Assert(stream.Position == 0);
        return stream;
    }

    public static MemoryStream GetMemoryStream(int length)
    {
        var stream = MemStreamManager.GetStream("RobustMemoryManager", length);
        DebugTools.Assert(stream.Position == 0);
        return stream;
    }
}
