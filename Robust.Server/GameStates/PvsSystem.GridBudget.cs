using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

// Only chunk indices survive across frames. Never retain a pooled state, a fixture
// set or tile arrays, and never mutate component states shared with other sessions.
internal sealed class PvsGridTransfer
{
    internal sealed class Pending(ushort netId)
    {
        public readonly ushort NetId = netId;
        public readonly HashSet<Vector2i> Remaining = new();
        public readonly List<Vector2i> Sent = new();
        public GameTick SentAt;
        public bool WaitingForViewer;
    }

    public readonly Dictionary<EntityUid, Pending> Streams = new();
    public long Bytes;
    public int GridCount;
    public int ChunkCount;
    public EntityUid LargestGrid;
    public long LargestBytes;
    public int Deferred;
    public bool Paced;
    public bool PrioritizeLocal;
    public int ByteLimit { get; private set; }
    private int _startupPages;
    private bool _slowStartup;

    public void BeginPage(int limit, bool largeFull, GameTick previous, GameTick ack, GameTick receivedAt, uint tickRate)
    {
        if (largeFull || !Paced)
        {
            _startupPages = largeFull ? 5 : 0;
            _slowStartup = false;
        }
        else if (_startupPages > 0 && ack >= previous)
        {
            // Count acknowledged pages, never elapsed ticks, admission failures or retries.
            _startupPages--;
            _slowStartup |= receivedAt >= previous + Math.Max(1u, (tickRate + 3) / 4);
        }

        // Avoid another very large blocking page on a slow link. A fast link
        // can go straight back to the configured budget after buffer fill.
        ByteLimit = _startupPages > 0 ? Math.Min(limit, 1024 * 1024)
            : _slowStartup ? Math.Min(limit, 4 * 1024 * 1024)
            : limit;
    }

    public void Charge(EntityUid uid, int chunks, long bytes)
    {
        Bytes += bytes;
        GridCount++;
        ChunkCount += chunks;
        if (bytes <= LargestBytes)
            return;
        LargestGrid = uid;
        LargestBytes = bytes;
    }

    public void Reset()
    {
        Streams.Clear();
        _startupPages = 0;
        _slowStartup = false;
        ByteLimit = 0;
        Paced = false;
        Deferred = 0;
        Bytes = 0;
    }
}

internal sealed partial class PvsSystem
{
    private int _gridBytes = PvsUpdateCVars.GridBytes.DefaultValue;

    // NetSerializer charges the collection allocations of the entire message,
    // before compression. Include space for dictionaries, fixture sets and strings.
    // Leave most of the client's 64 MiB allowance for non-grid components.
    internal static long GridChunkBytes(in ChunkDatum chunk)
        => GridChunkBytes(chunk.TileData?.Length ?? 0, chunk.Fixtures);

    internal static long GridChunkBytes(long tileCount, HashSet<string>? fixtures)
    {
        long bytes = 256 + tileCount * Unsafe.SizeOf<Tile>();
        if (fixtures != null)
            foreach (var id in fixtures)
                bytes += 64 + sizeof(char) * (long) id.Length;
        return bytes;
    }

    // The client buffers a full state and, by default, four follow-ups
    // before applying them. On a large world every grid page waits for a
    // real ACK, so filling that buffer with distant tiles delays local play.
    // Estimate only the mandatory tile arrays, once at full synchronization.
    private bool LargeInitialTransfer()
    {
        long bytes = 0;
        foreach (var ent in _cachedForceOverride)
        {
            if (!TryComp<MapGridComponent>(ent.Uid, out var grid))
                continue;
            bytes += (long) grid.ChunkCount * grid.ChunkSize * grid.ChunkSize * Unsafe.SizeOf<Tile>();
            if (bytes >= 8 * 1024 * 1024)
                return true;
        }

        return false;
    }

    private void BeginGridTransfer(PvsSession session)
    {
        var page = session.Grids;
        var largeFull = session.FromTick == GameTick.Zero && _gridBytes > 1024 * 1024 && LargeInitialTransfer();
        page.BeginPage(_gridBytes, largeFull, session.LastSerializedTick, session.LastReceivedAck,
            session.LastAckProgressTick, _gameTiming.TickRate);
        page.PrioritizeLocal = page.Paced || session.LastSerializedTick == GameTick.Zero;
        page.Paced = false;
        page.Bytes = 0;
        page.GridCount = page.ChunkCount = 0;
        page.LargestGrid = EntityUid.Invalid;
        page.LargestBytes = 0;
        page.Deferred = 0;
        foreach (var (uid, stream) in page.Streams)
        {
            if (stream.SentAt <= session.LastReceivedAck)
                stream.Remaining.ExceptWith(stream.Sent);
            stream.Sent.Clear();
            if (stream.Remaining.Count == 0 || !HasComp<MapGridComponent>(uid))
                page.Streams.Remove(uid);
        }
    }

    // A regular grid that did not fit can wait outside visibility/ACK history.
    // An individually oversized grid (or an already known one) must make progress
    // using the existing full state followed by ordinary chunk delta states.
    private bool BudgetGrid(PvsSession session, EntityUid uid, ref EntityState state, bool canDefer)
    {
        var page = session.Grids;
        var changes = (List<ComponentChange>) state.ComponentChanges.Value;
        for (var i = 0; i < changes.Count; i++)
        {
            var change = changes[i];
            var full = change.State as MapGridComponentState;
            var chunks = full?.FullGridData ?? (change.State as MapGridComponentDeltaState)?.ChunkData;
            if (chunks == null)
                continue;

            long cost = full == null ? 0 : 1024;
            foreach (var chunk in chunks.Values)
                cost += GridChunkBytes(chunk);

            if (full != null)
                page.Streams.Remove(uid); // A new full state replaces any partial baseline.
            if (page.Bytes + cost <= page.ByteLimit && !page.Streams.ContainsKey(uid))
            {
                page.Charge(uid, chunks.Count, cost);
                return true;
            }

            if (canDefer && full != null && page.Bytes != 0)
            {
                page.Deferred++;
                return false;
            }

            if (!page.Streams.TryGetValue(uid, out var stream))
            {
                stream = new(change.NetID);
                page.Streams.Add(uid, stream);
            }
            // Merge edits, additions and deletions made while paging. Get the latest
            // values when sending, even if a chunk disappeared and was re-created.
            stream.Remaining.UnionWith(chunks.Keys);
            if (full != null)
                stream.WaitingForViewer = true;

            var part = NextGridPage(session, uid, stream, full != null, chunks);
            changes[i] = new(change.NetID, part, _gameTiming.CurTick);
            state = new(state.NetEntity, changes, _gameTiming.CurTick, state.NetComponents);
            return true;
        }

        return true;
    }

    private void PrioritizeViewerChunks(PvsSession session, EntityUid uid, ushort size, PvsGridTransfer.Pending stream)
    {
        var xform = FrameTransform(uid);
        foreach (var eye in session.ViewerData)
        {
            if (eye.Map != xform.MapUid)
                continue;
            var local = Vector2.Transform(eye.Coordinates.Position, _transform.GetInvWorldMatrix(uid)) / size;
            var keys = new List<Vector2i>(stream.Remaining);
            keys.Sort((a, b) => Vector2.DistanceSquared(a + new Vector2(.5f), local)
                .CompareTo(Vector2.DistanceSquared(b + new Vector2(.5f), local)));
            stream.Remaining.Clear();
            stream.Remaining.UnionWith(keys);
            stream.WaitingForViewer = false;
            break;
        }
    }

    private IComponentState NextGridPage(PvsSession session, EntityUid uid, PvsGridTransfer.Pending stream, bool full,
        Dictionary<Vector2i, ChunkDatum>? current = null)
    {
        var page = session.Grids;
        var grid = Comp<MapGridComponent>(uid);
        // A lobby can send the first page before the player has an eye.
        // Reorder only unsent chunks once a viewer on this map is available.
        if (stream.WaitingForViewer && session.ViewerData.Length != 0)
            PrioritizeViewerChunks(session, uid, grid.ChunkSize, stream);
        var data = new Dictionary<Vector2i, ChunkDatum>();
        long cost = 0;
        foreach (var key in stream.Remaining)
        {
            // Only reuse native data from this frame. For continuation pages, price
            // the next chunk before allocating the tile array: it may not fit.
            MapChunk? source = null;
            long bytes;
            if (current != null && current.TryGetValue(key, out var datum))
                bytes = GridChunkBytes(datum);
            else
            {
                datum = ChunkDatum.Empty;
                bytes = grid.Chunks.TryGetValue(key, out source)
                    ? GridChunkBytes((long) grid.ChunkSize * grid.ChunkSize, source.Fixtures)
                    : GridChunkBytes(datum);
            }

            // Always allow the first atomic chunk, including an oversized one.
            if (page.Bytes + cost != 0 && page.Bytes + cost + bytes > page.ByteLimit)
                break;

            if (source != null)
                datum = ChunkDatum.CreateModified(source.CopyTileData(grid.ChunkSize), source.Fixtures, source.CachedBounds);
            data.Add(key, datum);
            stream.Sent.Add(key);
            cost += bytes;
        }

        page.Charge(uid, data.Count, cost);
        stream.SentAt = _gameTiming.CurTick;
        page.Paced = true;
        return full
            ? new MapGridComponentState(grid.ChunkSize, data, grid.LastTileModifiedTick)
            : new MapGridComponentDeltaState(grid.ChunkSize, data, grid.LastTileModifiedTick);
    }

    private void FinishGridTransfer(PvsSession session)
    {
        var page = session.Grids;
        var tick = _gameTiming.CurTick;
        // A completely static grid won't have a native component change in the
        // next frame. Merge its continuation into the entity's other changes.
        foreach (var (uid, stream) in page.Streams)
        {
            if (stream.SentAt == tick)
                continue;
            // Content can remove a grid's force-send override. Never send
            // synthetic updates outside its ordinary visibility lifetime.
            if (CullingEnabled && !session.DisableCulling &&
                session.DataMemory.Read(_metaQuery.GetComponent(uid).PvsData.Index).LastSeen != tick)
                continue;
            page.Paced = true;
            if (page.Bytes >= page.ByteLimit || !ContinueGrid(session, uid, stream))
                break;
        }

        page.Paced |= page.Deferred != 0;
        if (page.Paced)
        {
            var prototype = _metaQuery.TryGetComponent(page.LargestGrid, out var meta) ? meta.EntityPrototype?.ID : null;
            Log.Debug($"PVS grid page for {session.Session}: grids={page.GridCount} tile_chunks={page.ChunkCount} " +
                      $"estimated={page.Bytes} limit={page.ByteLimit} deferred={page.Deferred} partial={page.Streams.Count} " +
                      $"largest={page.LargestGrid}/{prototype} largest_bytes={page.LargestBytes} ack={session.LastReceivedAck}");
        }
    }

    private bool ContinueGrid(PvsSession session, EntityUid uid, PvsGridTransfer.Pending stream)
    {
        var net = GetNetEntity(uid);
        var delta = NextGridPage(session, uid, stream, false);
        if (stream.Sent.Count == 0)
            return false;
        var tick = _gameTiming.CurTick;
        var index = session.States.FindIndex(s => s.NetEntity == net);
        var state = index < 0 ? null : session.States[index];
        var changes = state == null ? GetComponentChangeList(1) : (List<ComponentChange>) state.ComponentChanges.Value;
        changes.RemoveAll(c => c.NetID == stream.NetId);
        changes.Add(new(stream.NetId, delta, tick));
        var updated = new EntityState(net, changes, tick, state?.NetComponents);
        if (index < 0)
            session.States.Add(updated);
        else
            session.States[index] = updated;
        return true;
    }

    private void BudgetUnculledGrids(PvsSession session)
    {
        // With culling disabled, children can already be in this snapshot. Keep
        // their roots present and page just the tiles. Replays use a separate path.
        var homeIndex = -1;
        if (session.Viewers.Length != 0 && session.Viewers[0].Comp1.GridUid is { } home)
        {
            var net = GetNetEntity(home);
            homeIndex = session.States.FindIndex(s => s.NetEntity == net);
            if (homeIndex >= 0)
            {
                var state = session.States[homeIndex];
                BudgetGrid(session, home, ref state, false);
                session.States[homeIndex] = state;
            }
        }
        for (var i = 0; i < session.States.Count; i++)
        {
            if (i == homeIndex)
                continue;
            var state = session.States[i];
            var uid = GetEntity(state.NetEntity);
            if (!HasComp<MapGridComponent>(uid))
                continue;
            BudgetGrid(session, uid, ref state, false);
            session.States[i] = state;
        }
    }
}
