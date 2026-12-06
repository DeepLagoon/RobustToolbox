using System;
using System.Collections.Generic;
using Robust.Shared.GameObjects;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Mapping;

namespace Robust.Shared.EntitySerialization;

public sealed partial class EntityDeserializer
{
    // Controlled regressions can select the previous path. Ordinary synchronous
    // deserialization never uses this optimization; no CVar or wire change.
    internal bool ReadCoreComponentsInPlace { get; set; } = true;
    private IComponent? _coreReadTarget;
    private ISerializationManager.InstantiationDelegate<MetaDataComponent>? _metadataProvider;
    private ISerializationManager.InstantiationDelegate<TransformComponent>? _transformProvider;

    private MetaDataComponent MetadataReadTarget() => (MetaDataComponent) _coreReadTarget!;
    private TransformComponent TransformReadTarget() => (TransformComponent) _coreReadTarget!;

    private bool TryReadCoreComponent(IComponent component, MappingDataNode data)
    {
        // These sealed, hook-free components already exist on a newly allocated,
        // unpublished entity. Match a fresh temporary's serialized defaults,
        // leaving Owner, lifecycle, network identity and runtime caches alone.
        // CoreComponentSerializedFieldContract guards additions to this schema.
        _coreReadTarget = component;
        try
        {
            if (component is MetaDataComponent metadata)
            {
                metadata._entityName = null;
                metadata._entityDescription = null;
                metadata.NetSyncEnabled = true;
                var result = _seriMan.Read(data, this,
                    instanceProvider: _metadataProvider ??= MetadataReadTarget, notNullableOverride: true);
                if (!ReferenceEquals(result, metadata))
                    _seriMan.CopyTo(result, ref metadata, this, notNullableOverride: true);
                return true;
            }
            if (component is TransformComponent transform)
            {
                transform._parent = default;
                transform._localPosition = default;
                transform._localRotation = default;
                transform._noLocalRotation = false;
                transform._anchored = false;
                transform.GridTraversal = true;
                transform.NetSyncEnabled = true;
                var result = _seriMan.Read(data, this,
                    instanceProvider: _transformProvider ??= TransformReadTarget, notNullableOverride: true);
                if (!ReferenceEquals(result, transform))
                    _seriMan.CopyTo(result, ref transform, this, notNullableOverride: true);
                return true;
            }
            return false;
        }
        finally { _coreReadTarget = null; }
    }

    /// <summary>
    /// Allocate all IDs before reading component references, then load one complete entity
    /// per step. Only for pre-mapinit data on a private paused staging map.
    /// </summary>
    internal IEnumerable<GridLoadPhase> CreateEntitySteps(bool allowPostMapInit = false)
    {
        if (!allowPostMapInit && PostMapInit.Count != 0)
            throw new InvalidOperationException("Incremental grid loading requires pre-mapinit data.");
        _preserveReadPauseTimes = allowPostMapInit;
        foreach (var _ in AllocateEntitySteps(true))
            yield return GridLoadPhase.Allocate;
        if (Options.AssignMapIds) AllocateMapIds();
        foreach (var _ in LoadEntitySteps())
            yield return GridLoadPhase.Components;
        GetRootEntities();
        RemoveEmptyChunks();
        StoreGridTileMap();
        if (Options.AssignMapIds) AssignMapIds();
        CheckCategory();
        yield return GridLoadPhase.Prepare;
    }

    internal IEnumerable<GridLoadPhase> StartEntitySteps()
    {
        AdoptGrids();
        ValidateMapIds();
        BuildEntityHierarchy();
        yield return GridLoadPhase.Hierarchy;
        foreach (var _ in StartupEntitySteps(true))
            yield return GridLoadPhase.Startup;
        SetMapInitLifestage();
        if (_preserveReadPauseTimes)
        {
            foreach (var uid in PostMapInit)
            {
                if (_metaQuery.TryComp(uid, out var meta))
                {
                    // Preserve the read epoch of time-offset fields. Consumers
                    // such as power networks still need the pause notification.
                    var paused = new EntityPausedEvent();
                    EntMan.EventBus.RaiseLocalEvent(uid, ref paused);
                }
                yield return GridLoadPhase.Startup;
            }
        }
        // Pre-mapinit entities already inherited the staging map's pause during startup.
        // Preserve each entity's pause epoch instead of replacing it with the last tick.
        GetRootNodes();
        ProcessDeletions();
        yield return GridLoadPhase.Finalize;
    }
}

public enum GridLoadPhase : byte
{
    Read,
    Prepare,
    Allocate,
    Components,
    Hierarchy,
    Startup,
    MapInit,
    Finalize,
}
