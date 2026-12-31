using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NetSerializer;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Server.Serialization;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsGridPayloadTest
{
    [Test]
    public void FullGridPreservesNativeBytesAndRejectsChangedFixturesUntilNextBatch()
    {
        var types = new[]
        {
            typeof(MapGridComponentState), typeof(MapGridComponentDeltaState), typeof(ComponentChange),
            typeof(ChunkDatum), typeof(Tile), typeof(GameTick)
        };
        var native = new Serializer(types);
        var property = typeof(ServerRobustSerializer).GetProperty("StateWriter",
            BindingFlags.Instance | BindingFlags.NonPublic);
        var writer = (ITypeSerializer) property!.GetValue(new ServerRobustSerializer())!;
        var server = new Serializer(types, new Settings { CustomTypeSerializers = [writer] });
        var cache = new PvsGridPayload();
        var tiles = new Tile[256];
        tiles[0] = new Tile(3, 0, 1, 2);

        MapGridComponentState Grid(string first, string second)
        {
            var chunk = ChunkDatum.CreateModified(tiles, new HashSet<string> { first, second }, new Box2i(0, 0, 1, 1));
            return new MapGridComponentState(16, new Dictionary<Vector2i, ChunkDatum> { [default] = chunk }, new GameTick(10));
        }

        void CheckBytes(MapGridComponentState state)
        {
            var change = new ComponentChange(100, state, new GameTick(11));
            using var expected = new MemoryStream();
            native.SerializeDirect(expected, change);
            using var actual = new MemoryStream();
            using var buffer = PvsWriteBuffer.Rent(actual);
            Assert.That(buffer.GridPayload, Is.Null);
            buffer.GridPayload = cache;
            server.SerializeDirect(buffer, change);
            buffer.Flush();
            Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
        }

        bool Accepts(MapGridComponentState state)
        {
            using var target = new MemoryStream();
            using var buffer = PvsWriteBuffer.Rent(target);
            buffer.GridPayload = cache;
            return PvsGridPayload.TryWrite(server, buffer, state);
        }

        var original = Grid("a", "b");
        CheckBytes(original);
        CheckBytes(Grid("a", "b"));

        // The key (first tile array) and modification tick stay the same.
        // Rejection also proves the decorated writer actually populated the cache.
        var renamed = Grid("a", "c");
        Assert.That(Accepts(renamed), Is.False);
        CheckBytes(renamed);
        var reordered = Grid("b", "a");
        Assert.That(Accepts(reordered), Is.False);
        CheckBytes(reordered);
        Assert.That(Accepts(original), Is.True);

        cache.Clear();
        Assert.That(Accepts(renamed), Is.True);
        CheckBytes(renamed);
        Assert.That(Accepts(original), Is.False);
    }
}
