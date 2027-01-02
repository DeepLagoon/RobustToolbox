using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Robust.Shared.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

[CVarDefs]
internal static class PvsCandidateCacheCVars
{
    // Both paths retain recipient-specific state generation and authorization.
    public static readonly CVarDef<bool> Enabled = CVarDef.Create("net.pvs_component_candidates", true, CVar.SERVERONLY);
}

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
    private readonly Dictionary<EntityUid, TransformComponent> _frameTransforms = new();
    private GameTick _candidateTick;
    private GameTick _candidateFromTick;
    private bool _onDemandStates;

    // Cache component references, never their session-dependent states or authorization.
    // The game thread publishes this bounded snapshot before starting any state workers.
    private void PrepareComponentCandidates()
    {
        ClearComponentCandidates();
        if (!_configManager.GetCVar(PvsCandidateCacheCVars.Enabled) || _sessions.Length < CandidateMinimumViewers || _gameTiming.CurTick.Value <= CandidateHistoryTicks)
            return;

        _candidateTick = _gameTiming.CurTick;
        _candidateFromTick = _candidateTick - CandidateHistoryTicks;
        // На большом онлайне общий обход компонентов до запуска потоков
        // задерживает всех. Первый получатель соберёт запись на своём потоке.
        if (CullingEnabled && _updateLimit == 0 && _sessions.Length >= 16 && HasLargeDeltas(_sessions) &&
            !_configManager.GetCVar(PvsCommonStateCVars.Enabled))
        {
            _onDemandStates = true;
            return;
        }

        var references = 0;
        foreach (var session in _sessions)
        {
            foreach (var chunk in session.ChunkSet)
            {
                if (references >= CandidateEntityLimit * CandidateMinimumViewers)
                    break;
                references++;
                ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(_candidateViewers, chunk, out _);
                count++;
            }
            if (references >= CandidateEntityLimit * CandidateMinimumViewers)
                break;
        }

        // The reference budget bounds preparation, not its usefulness. Keep
        // candidates from the scanned prefix instead of discarding all work
        // when a large number of viewers/chunks exceeds that budget. Uncached
        // entities still follow the ordinary recipient-specific state path.

        var entities = 0;
        var remaining = CandidateComponentLimit;
        // Grids and maps are forced for every receiver but are not ordinary chunk contents.
        // Prepare their dirty component lists once, before the spatial scan spends the budget.
        // The same limits cover both sources. Entry/full states still use the original path.
        foreach (ref var entity in CollectionsMarshal.AsSpan(_cachedForceOverride))
        {
            if (++entities > CandidateEntityScanLimit ||
                entity.Meta.EntityLastModifiedTick > _candidateFromTick && !PrepareCandidate(in entity, ref remaining))
                return;
        }

        foreach (var (chunk, viewers) in _candidateViewers)
        {
            if (viewers < CandidateMinimumViewers)
                continue;
            foreach (ref var entity in CollectionsMarshal.AsSpan(chunk.Contents))
            {
                if (++entities > CandidateEntityScanLimit ||
                    entity.Meta.EntityLastModifiedTick > _candidateFromTick && !PrepareCandidate(in entity, ref remaining))
                    return;
            }
        }
    }

    private bool PrepareCandidate(in PvsChunk.ChunkEntity entity, ref int remaining)
    {
        var meta = entity.Meta;
        if (_candidateRanges.Count >= CandidateEntityLimit || meta.NetComponents.Count > remaining)
            return _candidateRanges.ContainsKey(entity.Uid);

        ref var range = ref CollectionsMarshal.GetValueRefOrAddDefault(_candidateRanges, entity.Uid, out var exists);
        if (exists)
            return true;

        remaining -= meta.NetComponents.Count;
        var start = _candidateComponents.Count;
        foreach (var entry in meta.NetComponents)
        {
            var component = entry.Value;
            if (component.LastModifiedTick > _candidateFromTick || component.Deleted || !component.Initialized)
                _candidateComponents.Add(entry);
        }
        range = (start, _candidateComponents.Count - start, meta.NetComponents.Count);
        if (_updateLimit > 0 && _xformQuery.TryGetComponent(entity.Uid, out var transform))
            _frameTransforms.TryAdd(entity.Uid, transform);
        return true;
    }

    private void ClearComponentCandidates()
    {
        ClearCommonComponentStates();
        _onDemandStates = false;
        _candidateTick = default;
        _candidateFromTick = default;
        _candidateComponents.Clear();
        _candidateRanges.Clear();
        _candidateViewers.Clear();
        _frameTransforms.Clear();
    }

    // References only, published before workers start; no shared state result,
    // visibility decision or ACK baseline is cached here.
    private TransformComponent FrameTransform(EntityUid uid)
        => _candidateTick == _gameTiming.CurTick && _frameTransforms.TryGetValue(uid, out var transform) && !transform.Deleted
            ? transform : _xformQuery.GetComponent(uid);

    private ComponentCandidates StateComponents(EntityUid uid, MetaDataComponent meta, GameTick fromTick, bool componentList)
    {
        // Full creations, delayed ACKs and component-list updates use the original dictionary.
        // Metadata can be dirtied again after the frame snapshot without changing the component count.
        if (!componentList && !_onDemandStates && _candidateTick == _gameTiming.CurTick && fromTick >= _candidateFromTick &&
            meta.LastModifiedTick <= fromTick &&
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
        public readonly int Count;

        public ComponentCandidates(ReadOnlySpan<KeyValuePair<ushort, IComponent>> components)
        {
            _cached = true;
            _components = components;
            _dictionary = default;
            _index = -1;
            Count = components.Length;
        }

        public ComponentCandidates(Dictionary<ushort, IComponent> components)
        {
            _cached = false;
            _components = default;
            _dictionary = components.GetEnumerator();
            _index = -1;
            Count = components.Count;
        }

        public ComponentCandidates GetEnumerator() => this;
        public KeyValuePair<ushort, IComponent> Current => _cached ? _components[_index] : _dictionary.Current;
        public bool MoveNext() => _cached ? ++_index < _components.Length : _dictionary.MoveNext();
    }
}
