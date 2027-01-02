using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using NetSerializer;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Robust.Server.Serialization;

// Decorate the installed full-grid writer. Its fields, order, reader and subtype
// discovery stay native. Unknown versions use the unmodified codec.
internal sealed partial class ServerRobustSerializer
{
    protected override ITypeSerializer? StateWriter
    {
        get
        {
            var type = typeof(Serializer).Assembly.GetType("NetSerializer.GenericSerializer");
            return type?.GetConstructor(Type.EmptyTypes)?.Invoke(null) is IDynamicTypeSerializer native
                && native.Handles(typeof(MapGridComponentState))
                ? new FullGridWriter(native)
                : null;
        }
    }

    private sealed class FullGridWriter(IDynamicTypeSerializer native) : IDynamicTypeSerializer
    {
        public bool Handles(Type type) => type == typeof(MapGridComponentState) ||
                                          type == typeof(EntityState) && native.Handles(type);
        public IEnumerable<Type> GetSubtypes(Type type) => native.GetSubtypes(type);
        public void GenerateReaderMethod(Serializer serializer, Type type, ILGenerator il)
            => native.GenerateReaderMethod(serializer, type, il);

        public void GenerateWriterMethod(Serializer serializer, Type type, ILGenerator il)
        {
            // The regular branch also handles replays, measurement, page writes
            // outside the PVS job and a miss encoded to a temporary MemoryStream.
            var fallback = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            var payload = type == typeof(EntityState) ? typeof(PvsMovementPayload) : typeof(PvsGridPayload);
            il.Emit(OpCodes.Call, payload.GetMethod(nameof(PvsGridPayload.TryWrite))!);
            il.Emit(OpCodes.Brfalse, fallback);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(fallback);
            native.GenerateWriterMethod(serializer, type, il);
        }
    }
}

// One batch only. Never share ACK decisions, tile paging, component headers,
// content states, fixture references or state objects between recipients.
internal sealed class PvsGridPayload
{
    private readonly ConcurrentDictionary<Tile[], Entry> _ready = new(concurrencyLevel: 8, capacity: 31);
    private int _attempts;
    private int _writers;
    // A single recipient catching up on a delayed ACK has no reuse opportunities.
    // Always write the first qualifying recipient through the native path.
    public bool CanShare() => Interlocked.Increment(ref _writers) > 1;

    // One exclusively owned slot per reservation, reused only after all workers
    // have joined. Keep at most 2 MiB of backing arrays across frames.
    private readonly MemoryStream?[] _scratch = new MemoryStream?[256];
    private const int MaxEntries = 512;

    private readonly record struct Chunk(Vector2i Key, Tile[] Tiles, Box2i? Bounds, string[] Fixtures);

    private sealed class Entry
    {
        private readonly ushort _size;
        private readonly GameTick _tick;
        private readonly Chunk[] _chunks;
        public readonly ArraySegment<byte> Payload;

        public Entry(MapGridComponentState state, ArraySegment<byte> bytes)
        {
            _size = state.ChunkSize;
            _tick = state.LastTileModifiedTick;
            _chunks = new Chunk[state.FullGridData.Count];
            var i = 0;
            foreach (var (key, data) in state.FullGridData)
            {
                var ids = new string[data.Fixtures!.Count];
                data.Fixtures.CopyTo(ids);
                _chunks[i++] = new Chunk(key, data.TileData!, data.CachedBounds, ids);
            }
            Payload = bytes;
        }

        public bool Matches(MapGridComponentState state)
        {
            if (_size != state.ChunkSize || _tick != state.LastTileModifiedTick ||
                _chunks.Length != state.FullGridData.Count)
                return false;

            // TileSnapshotCache only shares immutable arrays after comparing every
            // tile byte with the live chunk. Check identity, order and all remaining
            // inputs including fixture enumeration, even on a same-tick mutation.
            var i = 0;
            foreach (var (key, data) in state.FullGridData)
            {
                ref readonly var saved = ref _chunks[i++];
                if (key != saved.Key || !ReferenceEquals(saved.Tiles, data.TileData) ||
                    !Nullable.Equals(saved.Bounds, data.CachedBounds) ||
                    data.Fixtures == null || data.Fixtures.Count != saved.Fixtures.Length)
                    return false;
                var j = 0;
                foreach (var id in data.Fixtures)
                    if (saved.Fixtures[j++] != id)
                        return false;
            }
            return true;
        }
    }

    public static bool TryWrite(Serializer codec, Stream target, MapGridComponentState state)
    {
        if (target is not PvsWriteBuffer { GridPayload: { } cache } ||
            state?.FullGridData is not { Count: >= 1 and <= 8 } chunks || state.ChunkSize != 16)
            return false;
        using var iter = chunks.GetEnumerator();
        if (!iter.MoveNext() || iter.Current.Value.TileData is not { } tiles)
            return false;
        if (cache._ready.TryGetValue(tiles, out var saved))
        {
            if (!saved.Matches(state))
                return false;
            target.Write(saved.Payload.AsSpan());
            return true;
        }
        // No lock or delay waiting for a competing writer. Publish fully encoded,
        // immutable bytes only. Limit both the number and size of candidates.
        var index = Interlocked.Increment(ref cache._attempts) - 1;
        if (index >= MaxEntries)
            return false;
        foreach (var pair in chunks)
        {
            var data = pair.Value;
            if (data.TileData?.Length != 256 || data.Fixtures is not { Count: <= 32 })
                return false;
            foreach (var id in data.Fixtures)
                if (id == null || id.Length > 40)
                    return false;
        }
        var temp = index < cache._scratch.Length
            ? cache._scratch[index] ??= new MemoryStream(2048 * chunks.Count)
            : new MemoryStream(2048 * chunks.Count);
        codec.SerializeDirect(temp, state);
        if (!temp.TryGetBuffer(out var payload))
            return false;
        cache._ready.TryAdd(tiles, new Entry(state, payload));
        target.Write(payload.AsSpan());
        return true;
    }

    public void Clear()
    {
        _writers = 0;
        if (_attempts == 0)
            return;
        _ready.Clear();
        for (var i = 0; i < Math.Min(_attempts, _scratch.Length); i++)
        {
            if (_scratch[i] is not { } stream)
                continue;
            if (stream.Capacity > 8192)
                _scratch[i] = null;
            else
                stream.SetLength(0);
        }
        _attempts = 0;
    }
}
