using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture, NonParallelizable]
internal sealed class MapChunkSnapshotTests : OurRobustUnitTest
{
    private IRobustSerializer _serializer = null!;

    [OneTimeSetUp]
    public void InitializeSerializer()
    {
        _serializer = IoCManager.Resolve<IRobustSerializer>();
        _serializer.Initialize();
        IoCManager.Resolve<IRobustMappedStringSerializer>().LockStrings();
    }

    private static MapChunk Chunk(ushort size)
    {
        var chunk = new MapChunk(-2, 3, size);
        for (var x = 0; x < size; x++)
        for (var y = 0; y < size; y++)
            chunk.Tiles[x, y] = new Tile(x * size + y + 1, (byte)(x + y), (byte)x, (byte)y);
        return chunk;
    }

    private static Tile[] Reference(MapChunk chunk, ushort size)
    {
        var data = new Tile[size * (uint)size];
        for (var x = 0; x < size; x++)
        for (var y = 0; y < size; y++)
            data[x * size + y] = chunk.GetTile((ushort)x, (ushort)y);
        return data;
    }

    [TestCase((ushort)0)]
    [TestCase((ushort)1)]
    [TestCase((ushort)7)]
    [TestCase((ushort)16)]
    [TestCase((ushort)32)]
    public void SnapshotPreservesAllFieldsOrderingAndWireBytes(ushort size)
    {
        var chunk = Chunk(size);
        var expected = Reference(chunk, size);
        var actual = chunk.CopyTileData(size);
        Assert.That(actual, Is.EqualTo(expected));
        for (var i = 0; i < actual.Length; i++)
        {
            Assert.That(actual[i].TypeId, Is.EqualTo(expected[i].TypeId));
            Assert.That(actual[i].Flags, Is.EqualTo(expected[i].Flags));
            Assert.That(actual[i].Variant, Is.EqualTo(expected[i].Variant));
            Assert.That(actual[i].RotationMirroring, Is.EqualTo(expected[i].RotationMirroring));
        }
        byte[] Bytes(Tile[] tiles)
        {
            var state = new MapGridComponentState(size, new Dictionary<Vector2i, ChunkDatum>
            {
                [new Vector2i(-2, 3)] = ChunkDatum.CreateModified(tiles, new HashSet<string> { "fixture-1" }, new Box2i(0, 0, size, size)),
            }, new GameTick(2400000));
            using var stream = new MemoryStream();
            _serializer.SerializeDirect(stream, state);
            return stream.ToArray();
        }
        Assert.That(Bytes(actual), Is.EqualTo(Bytes(expected)));
        if (size == 0) return;
        var old = actual[0];
        chunk.Tiles[0, 0] = new Tile(1000);
        Assert.That(actual[0].TypeId, Is.EqualTo(old.TypeId), "Snapshots cannot alias the live tile array.");
        Assert.That(chunk.CopyTileData(size)[0].TypeId, Is.EqualTo(1000));
    }

    [Test]
    public void ConcurrentReadersShareOnlyIdenticalTilesWithinOneBatch()
    {
        var cache = new SharedMapSystem.TileSnapshotCache();
        var chunk = Chunk(16);
        var results = new Tile[64][];
        System.Threading.Tasks.Parallel.For(0, results.Length, i => results[i] = cache.Snapshot(chunk, 16));
        foreach (var result in results)
            Assert.That(result, Is.SameAs(results[0]));
        Assert.That(results[0], Is.EqualTo(Reference(chunk, 16)));

        chunk.Tiles[0, 0] = new Tile(1, rotationMirroring: 4);
        var changed = cache.Snapshot(chunk, 16);
        Assert.That(changed[0].RotationMirroring, Is.EqualTo(4));
        Assert.That(results[0][0].RotationMirroring, Is.Zero);
        chunk.Tiles[0, 0] = results[0][0];
        cache.Clear();
        Assert.That(cache.Snapshot(chunk, 16), Is.Not.SameAs(results[0]));
    }

    [Test]
    public void InconsistentSizesKeepTheOriginalSubsetAndBoundsBehavior()
    {
        var chunk = Chunk(7);
        Assert.That(chunk.CopyTileData(3), Is.EqualTo(Reference(chunk, 3)));
        Assert.Throws<ArgumentOutOfRangeException>(() => chunk.CopyTileData(8));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reference(chunk, 8));
    }

    [TestCase((ushort)16)]
    [TestCase((ushort)32)]
    public void ShortTileSnapshotCpuComparison(ushort size)
    {
        var chunk = Chunk(size);
        double Measure(bool copy)
        {
            var start = Stopwatch.GetTimestamp();
            long sum = 0;
            for (var i = 0; i < 4096; i++)
            {
                var data = copy ? chunk.CopyTileData(size) : Reference(chunk, size);
                sum += data[i % data.Length].TypeId;
            }
            Assert.That(sum, Is.GreaterThan(0));
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Measure(false); Measure(true);
        var old = new double[7]; var current = new double[7];
        for (var i = 0; i < 7; i++)
        {
            if ((i & 1) == 0) { old[i] = Measure(false); current[i] = Measure(true); }
            else { current[i] = Measure(true); old[i] = Measure(false); }
        }
        Array.Sort(old); Array.Sort(current);
        TestContext.Out.WriteLine($"PVS_TILE_SNAPSHOT side={size}; chunks=4096; old_ms={old[3]:F4}; copy_ms={current[3]:F4}");
    }
}
