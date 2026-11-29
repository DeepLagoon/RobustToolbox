using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Events;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;

namespace Robust.Shared.EntitySerialization.Systems;

public sealed partial class MapLoaderSystem
{
    /// <summary>
    /// Incrementally load one persisted entity graph onto an empty private, paused, uninitialized map.
    /// Only YAML parsing runs off-thread. Advance on the simulation thread and publish the root only
    /// after the owning durable store acknowledges delivery. Disposing stops allocation/startup;
    /// cancellation must then advance <see cref="IncrementalEntityLoad.CleanupSteps"/> to completion.
    /// </summary>
    public IncrementalEntityLoad BeginIncrementalEntityLoad(MapId stagingMap, Func<TextReader> openReader,
        DeserializationOptions? options = null, int maximumEntities = 512, EntityUid? stagingParent = null)
        => new(this, stagingMap, openReader, options ?? DeserializationOptions.Default, maximumEntities, stagingParent);

    public sealed class IncrementalEntityLoad : IDisposable
    {
        private readonly MapLoaderSystem _loader;
        private readonly MapId _map;
        private readonly EntityUid _mapUid;
        private readonly EntityUid? _stagingParent;
        private readonly Func<TextReader> _openReader;
        private readonly DeserializationOptions _options;
        private readonly int _maximumEntities;
        private readonly IEnumerator<GridLoadPhase> _steps;
        private EntityDeserializer? _deserializer;
        private bool _disposed;
        public bool Completed { get; private set; }
        public GridLoadPhase Phase { get; private set; }
        public EntityUid? Root { get; private set; }
        public IReadOnlyCollection<EntityUid> Entities => _deserializer?.Result.Entities ?? Empty;
        private static readonly HashSet<EntityUid> Empty = new();

        internal IncrementalEntityLoad(MapLoaderSystem loader, MapId map, Func<TextReader> openReader,
            DeserializationOptions options, int maximumEntities, EntityUid? stagingParent)
        {
            if (maximumEntities < 1 || !loader._mapSystem.MapExists(map) || !loader._mapSystem.IsPaused(map) ||
                loader._mapSystem.IsInitialized(map))
                throw new ArgumentException("Entity loads require a private paused pre-mapinit staging map and a positive entity limit.");
            _loader = loader; _map = map; _mapUid = loader._mapSystem.GetMap(map);
            _stagingParent = stagingParent;
            if (stagingParent is { } parent)
            {
                if (!loader.HasComp<MapGridComponent>(parent) || loader.Transform(parent).ParentUid != _mapUid ||
                    loader.Transform(parent).ChildCount != 0 || loader.Transform(_mapUid).ChildCount != 1)
                    throw new ArgumentException("Staging parent must be the only, empty grid of the private staging map.");
            }
            else if (loader.Transform(_mapUid).ChildCount != 0)
                throw new ArgumentException("Entity staging map must be empty.");
            _openReader = openReader; _options = options; _maximumEntities = maximumEntities;
            _steps = Load().GetEnumerator();
        }

        public bool MoveNext()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Completed) return false;
            var more = _steps.MoveNext();
            if (more) Phase = _steps.Current;
            else { Completed = true; Phase = GridLoadPhase.Finalize; }
            return more;
        }

        private IEnumerable<GridLoadPhase> Load()
        {
            var reader = _openReader();
            var read = Task.Run(() =>
            {
                using (reader)
                {
                    var documents = DataNodeParser.ParseYamlStream(reader).ToArray();
                    if (documents.Length != 1 || documents[0].Root is not MappingDataNode mapping)
                        throw new InvalidDataException("Expected one entity YAML document.");
                    return mapping;
                }
            });
            _ = read.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            while (!read.IsCompleted) yield return GridLoadPhase.Read;
            var ev = new BeforeEntityReadEvent(); _loader.RaiseLocalEvent(ev);
            _deserializer = new(_loader._dependency, read.GetAwaiter().GetResult(), _options, ev.RenamedPrototypes, ev.DeletedPrototypes);
            if (!_deserializer.TryProcessData() || _deserializer.Result.Category != FileCategory.Entity ||
                _deserializer.YamlEntities.Count is < 1 || _deserializer.YamlEntities.Count > _maximumEntities)
                throw new InvalidDataException("Snapshot is not a bounded single-entity graph.");
            yield return GridLoadPhase.Prepare;
            // The existing native pipeline preserves post-mapinit pause epochs and time-offset fields.
            foreach (var phase in _deserializer.CreateEntitySteps(allowPostMapInit: true)) yield return phase;
            if (_deserializer.Result.Maps.Count != 0 || _deserializer.Result.Grids.Count != 0 ||
                _deserializer.Result.Orphans.Count != 1 || _deserializer.Result.NullspaceEntities.Count != 0)
                throw new InvalidDataException("Snapshot must contain exactly one orphan root and no maps/grids.");
            var root = _deserializer.Result.Orphans.Single();
            _loader.MergeMaps(_deserializer, new MapLoadOptions { MergeMap = _map }, new HashSet<EntityUid>());
            // Grid-bound machinery must inherit its real parent before native component startup.
            // The staging grid belongs to the caller, never to the persisted item graph.
            if (_stagingParent is { } parent)
                _loader._xform.SetCoordinates(root, new EntityCoordinates(parent, 0, 0));
            yield return GridLoadPhase.Prepare;
            foreach (var phase in _deserializer.StartEntitySteps()) yield return phase;
            foreach (var _ in _loader._mapSystem.InitializeMapSteps(_mapUid)) yield return GridLoadPhase.MapInit;
            if (_loader.Deleted(root)) throw new InvalidDataException("Entity root was deleted during initialization.");
            Root = root;
        }

        /// <summary>
        /// Stop loading and remove partial allocations and initialization-spawned descendants leaf-first.
        /// One graph edge or entity deletion per step. The caller retains ownership of the empty staging map.
        /// Never call after publishing the loaded root into the world.
        /// </summary>
        public IEnumerable<bool> CleanupSteps()
        {
            Dispose();
            var queue = new Queue<EntityUid>(Entities);
            if (!_loader.Deleted(_mapUid))
            {
                foreach (var child in Children(_mapUid)) { queue.Enqueue(child); yield return true; }
            }
            var seen = new HashSet<EntityUid>();
            var adjacency = new Dictionary<EntityUid, List<EntityUid>>();
            while (queue.TryDequeue(out var uid))
            {
                if (_loader.Deleted(uid) || !seen.Add(uid)) continue;
                var descendants = new List<EntityUid>(); adjacency.Add(uid, descendants);
                foreach (var child in Children(uid)) { descendants.Add(child); queue.Enqueue(child); yield return true; }
                yield return true;
            }
            var visited = new HashSet<EntityUid>();
            var stack = new Stack<(EntityUid Uid, bool Expanded)>();
            foreach (var uid in seen)
            {
                stack.Push((uid, false));
                while (stack.TryPop(out var current))
                {
                    if (current.Expanded)
                    {
                        if (!_loader.Deleted(current.Uid)) _loader.Del(current.Uid);
                        yield return true;
                        continue;
                    }
                    if (!visited.Add(current.Uid)) continue;
                    stack.Push((current.Uid, true));
                    if (adjacency.TryGetValue(current.Uid, out var descendants))
                        foreach (var child in descendants) { stack.Push((child, false)); yield return true; }
                }
            }
        }

        private EntityUid[] Children(EntityUid uid)
        {
            // Never retain a live transform enumerator across an asynchronous callback/yield.
            var transform = _loader.Transform(uid);
            var children = new List<EntityUid>(transform.ChildCount);
            var enumerator = transform.ChildEnumerator;
            while (enumerator.MoveNext(out var child)) children.Add(child);
            return children.ToArray();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true; _steps.Dispose();
        }
    }
}
