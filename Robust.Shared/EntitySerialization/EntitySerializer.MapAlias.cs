using System;
using System.Collections.Generic;
using Robust.Shared.GameObjects;

namespace Robust.Shared.EntitySerialization;

public sealed partial class EntitySerializer
{
    private readonly HashSet<int> _externalMapAliases = new();

    /// <summary>
    /// Reserve an explicit external map anchor for a closed runtime region. The
    /// map and its other contents are not serialized. The caller must persist the
    /// returned YAML ID and supply the intended map to the matching region loader.
    /// Ordinary map/grid saves never use aliases and retain their existing contract.
    /// </summary>
    public int ReserveExternalMap(EntityUid map)
    {
        if (Options.Category != FileCategory.Save || Options.MissingEntityBehaviour != MissingEntityBehaviour.Ignore ||
            !_mapQuery.HasComp(map) || _gridQuery.HasComp(map) || EntityData.Count != 0)
            throw new InvalidOperationException("External maps require a closed runtime-region save.");
        ReserveYamlId(map);
        var id = YamlUidMap[map]; _externalMapAliases.Add(id); return id;
    }
}
