using System.Collections.Generic;
using System.Diagnostics;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

/// <summary>
/// Retains deletions until the oldest client baseline advances, but selects each client's own delta.
/// Writes and culling run outside the parallel state-building jobs; those jobs only read this history.
/// </summary>
internal sealed class PvsDeletionHistory
{
    private readonly List<(GameTick Tick, NetEntity Entity)> _entries = new();
    private int _first;

    public int Count => _entries.Count - _first;
    public int Capacity => _entries.Capacity;

    public void Add(NetEntity entity, GameTick tick)
    {
        Debug.Assert(_entries.Count == 0 || _entries[^1].Tick <= tick);
        _entries.Add((tick, entity));
    }

    /// <summary>
    /// Replaces a session-owned buffer with deletions strictly newer than its delta baseline.
    /// A zero baseline includes every retained record, preserving full-state/replay initialization.
    /// Selecting or sending a packet does not acknowledge anything or change shared retention.
    /// </summary>
    public void CopySince(GameTick baseline, List<NetEntity> destination)
    {
        destination.Clear();
        var start = baseline == GameTick.Zero ? _first : FindFirstAfter(baseline);
        destination.EnsureCapacity(_entries.Count - start);
        for (var i = start; i < _entries.Count; i++)
            destination.Add(_entries[i].Entity);
    }

    public void CullUntil(GameTick oldestBaseline)
    {
        _first = FindFirstAfter(oldestBaseline);
        if (_first == _entries.Count)
        {
            _entries.Clear();
            _first = 0;
        }
        else if (_first >= 4096 && _first >= _entries.Count / 2)
        {
            // Amortize compaction instead of shifting a large retained history on every ACK.
            _entries.RemoveRange(0, _first);
            _first = 0;
        }
    }

    private int FindFirstAfter(GameTick baseline)
    {
        var low = _first;
        var high = _entries.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (_entries[middle].Tick <= baseline)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }
}
