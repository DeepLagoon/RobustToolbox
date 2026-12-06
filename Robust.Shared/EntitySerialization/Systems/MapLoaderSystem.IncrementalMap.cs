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
    /// Restore a complete persisted runtime map on the simulation thread, one native
    /// allocation/component/startup step at a time. Parsing alone runs on a worker.
    /// The caller owns cleanup of every allocated entity on cancellation/failure.
    /// Restored maps remain paused and existing post-mapinit entities are not map-initialized again.
    /// </summary>
    public IncrementalMapLoad BeginIncrementalMapLoad(Func<TextReader> openReader) => new(this, openReader);

    public sealed class IncrementalMapLoad : IDisposable
    {
        private readonly MapLoaderSystem _loader;
        private readonly Func<TextReader> _openReader;
        private readonly IEnumerator<GridLoadPhase> _steps;
        private EntityDeserializer? _deserializer;
        private Task? _read;
        private bool _disposed;
        private static readonly HashSet<EntityUid> Empty = new();
        public IReadOnlyCollection<EntityUid> Entities => _deserializer?.Result.Entities ?? Empty;
        public IEnumerable<Entity<MapComponent>> AllocatedMaps => _deserializer?.Result.Maps ?? Enumerable.Empty<Entity<MapComponent>>();
        public Entity<MapComponent>? Map { get; private set; }
        public bool IsReading => _read is { IsCompleted: false };
        public bool Completed { get; private set; }

        internal IncrementalMapLoad(MapLoaderSystem loader, Func<TextReader> openReader)
        { _loader = loader; _openReader = openReader; _steps = Load().GetEnumerator(); }

        public bool MoveNext()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Completed) return false;
            if (_steps.MoveNext()) return true;
            Completed = true;
            return false;
        }

        private IEnumerable<GridLoadPhase> Load()
        {
            var read = Task.Run(() =>
            {
                using var reader = _openReader();
                var documents = DataNodeParser.ParseYamlStream(reader).ToArray();
                if (documents.Length != 1 || documents[0].Root is not MappingDataNode data)
                    throw new InvalidDataException("Expected one runtime map document.");
                return data;
            });
            _read = read;
            _ = read.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            while (!read.IsCompleted) yield return GridLoadPhase.Read;
            var data = read.GetAwaiter().GetResult(); _read = null;
            var ev = new BeforeEntityReadEvent(); _loader.RaiseLocalEvent(ev);
            _deserializer = new(_loader._dependency, data, new DeserializationOptions
            {
                AssignMapIds = true, InitializeMaps = false, PauseMaps = true, LogInvalidEntities = false,
            }, ev.RenamedPrototypes, ev.DeletedPrototypes);
            if (!_deserializer.TryProcessData()) throw new InvalidDataException("Invalid persisted runtime map.");
            foreach (var phase in _deserializer.CreateEntitySteps(allowPostMapInit: true)) yield return phase;
            var result = _deserializer.Result;
            if (result.Category != FileCategory.Map || result.Maps.Count != 1 || result.Orphans.Count != 0 || result.NullspaceEntities.Count != 0)
                throw new InvalidDataException("Runtime snapshot must contain exactly one complete map.");
            foreach (var map in result.Maps) _loader._mapSystem.SetPaused(new Entity<MapComponent?>(map.Owner, map.Comp), true);
            foreach (var phase in _deserializer.StartEntitySteps()) yield return phase;
            // No InitializeMapSteps here: a runtime surface must never generate its stock twice.
            Map = result.Maps.Single();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true; _steps.Dispose();
        }
    }
}
