using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;

namespace Robust.Shared.EntitySerialization.Systems;

public sealed partial class MapLoaderSystem
{
    /// <summary>
    /// Load a closed collection of grids/items on a private paused staging map.
    /// References to the explicit map alias resolve to the final world map; only
    /// transform roots are staged. No world entity is allocated, started or paused.
    /// The caller publishes all roots together and owns cancellation cleanup.
    /// </summary>
    public IncrementalRegionLoad BeginIncrementalRegionLoad(EntityUid world, EntityUid staging,
        int mapAlias, Func<TextReader> reader) => new(this, world, staging, mapAlias, reader);

    public sealed class IncrementalRegionLoad : IDisposable
    {
        private readonly MapLoaderSystem _loader;
        private readonly EntityUid _world, _staging;
        private readonly int _alias;
        private readonly Func<TextReader> _reader;
        private Task<MappingDataNode>? _read;
        private readonly IEnumerator<bool> _steps;
        private EntityDeserializer? _data;
        private bool _disposed, _complete;
        private static readonly HashSet<EntityUid> Empty = new();
        public IReadOnlyCollection<EntityUid> Entities => _data?.Result.Entities ?? Empty;
        public readonly List<EntityUid> Roots = new();
        public EntityUid ResolveYaml(int id) => _data!.UidMap[id];
        public GridLoadPhase Phase { get; private set; }
        public bool WaitingForRead => _read is { IsCompleted: false };

        internal IncrementalRegionLoad(MapLoaderSystem loader, EntityUid world, EntityUid staging, int alias, Func<TextReader> reader)
        {
            if (!loader._mapQuery.TryComp(world, out _) || !loader._mapQuery.TryComp(staging, out var map) || !map.MapPaused || world == staging)
                throw new ArgumentException("Expected distinct world and private paused staging maps.");
            _loader = loader; _world = world; _staging = staging; _alias = alias; _reader = reader;
            _steps = Load().GetEnumerator();
        }

        public bool MoveNext()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_complete) return false;
            if (_steps.MoveNext()) return true;
            _complete = true; return false;
        }

        private IEnumerable<bool> Load()
        {
            Phase = GridLoadPhase.Read;
            var read = _read ??= Task.Run(() =>
            {
                using var reader = _reader(); var documents = DataNodeParser.ParseYamlStream(reader).ToArray();
                if (documents.Length != 1 || documents[0].Root is not MappingDataNode node)
                    throw new InvalidDataException("Invalid runtime region.");
                return node;
            });
            _ = read.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            while (!read.IsCompleted) yield return true;
            Phase = GridLoadPhase.Prepare;
            var ev = new BeforeEntityReadEvent(); _loader.RaiseLocalEvent(ev);
            _data = new(_loader._dependency, read.GetAwaiter().GetResult(), new DeserializationOptions
            { AssignMapIds = true, StoreYamlUids = true, LogInvalidEntities = false }, ev.RenamedPrototypes, ev.DeletedPrototypes);
            if (!_data.TryProcessData() || _data.YamlEntities.ContainsKey(_alias)) throw new InvalidDataException("Invalid external map alias.");
            _data.UidMap.Add(_alias, _world);
            _data.AllocatedMapIds.Add(_alias, _loader._mapQuery.GetComponent(_world).MapId);
            foreach (var phase in _data.CreateEntitySteps(allowPostMapInit: true)) { Phase = phase; yield return true; }
            if (_data.Result.Category != FileCategory.Save || _data.Result.Maps.Count != 0 || _data.Result.NullspaceEntities.Count != 0)
                throw new InvalidDataException("Expected a closed runtime region without map entities.");
            foreach (var uid in _data.Result.Entities)
            {
                Phase = GridLoadPhase.Hierarchy;
                var transform = _loader.Transform(uid);
                if (transform.ParentUid == _world)
                {
                    Roots.Add(uid);
                    _loader._xform.SetCoordinates(uid, transform, new(_staging, transform.LocalPosition));
                }
                yield return true;
            }
            if (Roots.Count == 0) throw new InvalidDataException("Region has no roots.");
            foreach (var phase in _data.StartEntitySteps()) { Phase = phase; yield return true; }
            Phase = GridLoadPhase.Finalize;
        }

        public void Dispose() { if (_disposed) return; _disposed = true; _steps.Dispose(); }
    }
}
