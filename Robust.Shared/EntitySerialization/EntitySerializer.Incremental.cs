using System;
using System.Collections.Generic;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Serialization.Manager;

namespace Robust.Shared.EntitySerialization;

public sealed partial class EntitySerializer
{
    private readonly Dictionary<(EntityUid Entity, string Component), MappingDataNode> _componentOverrides = new();

    /// <summary>
    /// Prepare a large component without serializing its complete data field in one simulation tick.
    /// The caller advances/disposes on the game thread. Only owned data nodes survive a yield;
    /// live components and the current serialization context are never temporarily replaced.
    /// </summary>
    public IEnumerable<bool> PrepareComponentSteps(EntityUid uid, string name,
        Func<EntitySerializer, IEnumerable<MappingDataNode?>> prepare)
    {
        using var steps = prepare(this).GetEnumerator();
        while (true)
        {
            var previousEntity = CurrentEntity;
            var previousComponent = CurrentComponent;
            var previousYaml = CurrentEntityYamlUid;
            bool more;
            try
            {
                CurrentEntity = new Entity<MetaDataComponent>(uid, _metaQuery.GetComponent(uid));
                CurrentComponent = name;
                CurrentEntityYamlUid = GetYamlUid(uid);
                more = steps.MoveNext();
                if (more && steps.Current is { } node) _componentOverrides[(uid, name)] = node;
            }
            finally
            {
                CurrentEntity = previousEntity;
                CurrentComponent = previousComponent;
                CurrentEntityYamlUid = previousYaml;
            }
            if (!more) yield break;
            yield return true;
        }
    }

    /// <summary>Capture one native grid chunk per step using the normal map chunk writer and tile palette.</summary>
    public IEnumerable<bool> PrepareGridComponentSteps(EntityUid uid)
    {
        return PrepareComponentSteps(uid, _factory.GetComponentName<MapGridComponent>(), PrepareGrid);
        IEnumerable<MappingDataNode?> PrepareGrid(EntitySerializer serializer)
        {
            var grid = _gridQuery.GetComponent(uid);
            var header = new MapGridComponent
            {
                GridIndex = grid.GridIndex, ChunkSize = grid.ChunkSize, TileSize = grid.TileSize, CanSplit = grid.CanSplit,
            };
            var node = _serialization.WriteValueAs<MappingDataNode>(typeof(MapGridComponent), header, alwaysWrite: true, context: serializer);
            var chunks = new MappingDataNode();
            node["chunks"] = chunks;
            foreach (var (indices, chunk) in grid.Chunks)
            {
                chunks.Add((ValueDataNode) _serialization.WriteValue(indices, alwaysWrite: true, context: serializer),
                    _serialization.WriteValue(chunk, alwaysWrite: true, notNullableOverride: true, context: serializer));
                yield return null;
            }
            yield return node;
        }
    }
}
