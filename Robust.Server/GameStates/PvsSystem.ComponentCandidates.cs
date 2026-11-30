using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    private const int CandidateHistoryTicks = 8;
    private const int CandidateMinimumViewers = 4;
    private const int CandidateEntityLimit = 4096;
    private const int CandidateEntityScanLimit = 32768;
    private const int CandidateComponentLimit = 65536;
    private readonly Dictionary<PvsChunk, int> _candidateViewers = new();
    private readonly Dictionary<EntityUid, (int Start, int Count, int Total)> _candidateRanges = new();
    private readonly List<KeyValuePair<ushort, IComponent>> _candidateComponents = new();
    private GameTick _candidateTick;
    private GameTick _candidateFromTick;

    // Cache component references, never their session-dependent states or authorization.
    // The game thread publishes this bounded snapshot before starting any state workers.
    private void PrepareComponentCandidates()
    {
        ClearComponentCandidates();
        if (_sessions.Length < CandidateMinimumViewers || _gameTiming.CurTick.Value <= CandidateHistoryTicks)
            return;

        _candidateTick = _gameTiming.CurTick;
        _candidateFromTick = _candidateTick - CandidateHistoryTicks;
        var references = 0;
        foreach (var session in _sessions)
        foreach (var chunk in session.ChunkSet)
        {
            if (++references > CandidateEntityLimit * CandidateMinimumViewers)
                return;
            ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(_candidateViewers, chunk, out _);
            count++;
        }

        var entities = 0;
        var remaining = CandidateComponentLimit;
        foreach (var (chunk, viewers) in _candidateViewers)
        {
            if (viewers < CandidateMinimumViewers)
                continue;
            foreach (ref var entity in CollectionsMarshal.AsSpan(chunk.Contents))
            {
                if (++entities > CandidateEntityScanLimit)
                    return;
                var meta = entity.Meta;
                if (meta.EntityLastModifiedTick <= _candidateFromTick || _candidateRanges.ContainsKey(entity.Uid))
                    continue;
                if (_candidateRanges.Count >= CandidateEntityLimit)
                    return;
                remaining -= meta.NetComponents.Count;
                if (remaining < 0)
                    return;
                var start = _candidateComponents.Count;
                foreach (var entry in meta.NetComponents)
                {
                    var component = entry.Value;
                    if (component.LastModifiedTick > _candidateFromTick || component.Deleted || !component.Initialized)
                        _candidateComponents.Add(entry);
                }
                _candidateRanges.Add(entity.Uid, (start, _candidateComponents.Count - start, meta.NetComponents.Count));
            }
        }
    }

    private void ClearComponentCandidates()
    {
        _candidateTick = default;
        _candidateFromTick = default;
        _candidateComponents.Clear();
        _candidateRanges.Clear();
        _candidateViewers.Clear();
    }

    private ComponentCandidates StateComponents(EntityUid uid, MetaDataComponent meta, GameTick fromTick, bool componentList)
    {
        // Full creations, delayed ACKs and component-list updates use the original dictionary.
        if (!componentList && _candidateTick == _gameTiming.CurTick && fromTick >= _candidateFromTick &&
            _candidateRanges.TryGetValue(uid, out var range) && range.Total == meta.NetComponents.Count)
            return new ComponentCandidates(CollectionsMarshal.AsSpan(_candidateComponents).Slice(range.Start, range.Count));
        return new ComponentCandidates(meta.NetComponents);
    }

    private ref struct ComponentCandidates
    {
        private readonly bool _cached;
        private readonly ReadOnlySpan<KeyValuePair<ushort, IComponent>> _components;
        private Dictionary<ushort, IComponent>.Enumerator _dictionary;
        private int _index;

        public ComponentCandidates(ReadOnlySpan<KeyValuePair<ushort, IComponent>> components)
        {
            _cached = true;
            _components = components;
            _dictionary = default;
            _index = -1;
        }

        public ComponentCandidates(Dictionary<ushort, IComponent> components)
        {
            _cached = false;
            _components = default;
            _dictionary = components.GetEnumerator();
            _index = -1;
        }

        public ComponentCandidates GetEnumerator() => this;
        public KeyValuePair<ushort, IComponent> Current => _cached ? _components[_index] : _dictionary.Current;
        public bool MoveNext() => _cached ? ++_index < _components.Length : _dictionary.MoveNext();
    }
}
