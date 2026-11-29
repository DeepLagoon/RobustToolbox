using System;
using System.Collections.Generic;
using Robust.Shared.GameObjects;
using Robust.Shared.Utility;

namespace Robust.Shared.EntitySerialization;

public sealed partial class EntitySerializer
{
    /// <summary>
    /// Serialize one explicitly approved live entity even if its prototype is excluded from ordinary
    /// map saves. Intended for validated runtime escrow graphs. Does not recursively include children
    /// and never accepts a map/grid. Ordinary map serialization and its MapSavable policy are unchanged.
    /// </summary>
    public void SerializeRuntimeEntity(EntityUid uid, IReadOnlySet<EntityUid> approved)
    {
        if (Options.MissingEntityBehaviour != MissingEntityBehaviour.Ignore ||
            !approved.Contains(uid) || _mapQuery.HasComp(uid) || _gridQuery.HasComp(uid) ||
            !_metaQuery.TryComp(uid, out var metadata) || metadata.EntityLifeStage < EntityLifeStage.Initialized ||
            metadata.EntityLifeStage >= EntityLifeStage.Terminating)
            throw new ArgumentException("Expected an explicitly approved, initialized non-map runtime entity.");
        bool allowed = true;
        OnIsSerializeable?.Invoke(new Entity<MetaDataComponent>(uid, metadata), ref allowed);
        if (!allowed) throw new ArgumentException("Runtime entity was rejected by the serializer's graph filter.");
        DebugTools.AssertNull(CurrentEntity);
        ReserveYamlId(uid);
        SerializeEntityInternal(uid);
        DebugTools.AssertNull(CurrentEntity);
        if (_autoInclude.Count != 0) ProcessAutoInclude();
    }
}
