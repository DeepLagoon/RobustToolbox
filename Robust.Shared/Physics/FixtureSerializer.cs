using System.Collections.Generic;
using System.IO;
using Robust.Shared.EntitySerialization;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Validation;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Serialization.TypeSerializers.Interfaces;

namespace Robust.Shared.Physics;

/// <summary>
/// Special-case to avoid writing grid fixtures.
/// </summary>
public sealed class FixtureSerializer : ITypeSerializer<Dictionary<string, Fixture>, MappingDataNode>, ITypeCopier<Dictionary<string, Fixture>>
{
    public ValidationNode Validate(ISerializationManager serializationManager, MappingDataNode node,
        IDependencyCollection dependencies, ISerializationContext? context = null)
    {
        var seq = new List<ValidationNode>(node.Count);
        var keys = new HashSet<string>();

        foreach (var subNode in node)
        {
            if (!keys.Add(subNode.Key))
            {
                seq.Add(new ErrorNode(new ValueDataNode(subNode.Key), $"Found duplicate fixture ID {subNode.Key}"));
                continue;
            }

            try
            {
                seq.Add(serializationManager.ValidateNode<Fixture>(RestoreLegacyShapeTag(subNode.Key, subNode.Value), context));
            }
            catch (InvalidDataException error)
            {
                seq.Add(new ErrorNode(subNode.Value, error.Message));
            }
        }

        return new ValidatedSequenceNode(seq);
    }

    public Dictionary<string, Fixture> Read(ISerializationManager serializationManager, MappingDataNode node, IDependencyCollection dependencies,
        SerializationHookContext hookCtx, ISerializationContext? context = null, ISerializationManager.InstantiationDelegate<Dictionary<string, Fixture>>? instantiation = default)
    {
        var value = instantiation != null ? instantiation() : new Dictionary<string, Fixture>(node.Count);

        foreach (var subNode in node)
        {
            var data = RestoreLegacyShapeTag(subNode.Key, subNode.Value);
            var fixture = serializationManager.Read<Fixture>(data, hookCtx, context, notNullableOverride: true);
            value.Add(subNode.Key, fixture);
        }

        return value;
    }

    /// <summary>
    /// Some historical entity snapshots retained complete shape fields but lost YAML type tags.
    /// Recover only recognized layouts. Never mutate the source mapping (it can be shared with
    /// prototype data), replace geometry with a default, or override an explicitly tagged shape.
    /// </summary>
    private static DataNode RestoreLegacyShapeTag(string fixtureId, DataNode data)
    {
        if (data is not MappingDataNode fixture ||
            !fixture.TryGet<MappingDataNode>("shape", out var shape) ||
            !string.IsNullOrEmpty(shape.Tag))
            return data;

        string? type = null;
        if (shape.ContainsKey("bounds") && shape.Count == 1)
            type = "PhysShapeAabb";
        else if (shape.ContainsKey("vertex1") && shape.ContainsKey("vertex2") &&
                 OnlyFields(shape, "vertex0", "vertex1", "vertex2", "vertex3", "oneSided", "radius"))
            type = "EdgeShape";
        else if (shape.ContainsKey("vertices") && shape.ContainsKey("prevVertex") && shape.ContainsKey("nextVertex") &&
                 OnlyFields(shape, "vertices", "prevVertex", "nextVertex", "radius"))
            type = "ChainShape";
        else if (shape.ContainsKey("vertices") && shape.ContainsKey("radius") && shape.Count == 2)
            type = "PolygonShape";
        else if (shape.ContainsKey("position") && shape.ContainsKey("radius") && shape.Count == 2)
            type = "PhysShapeCircle";

        if (type == null)
            throw new InvalidDataException($"Fixture '{fixtureId}' has a shape without a !type tag and no recognized legacy shape layout. Geometry was not replaced.");

        var restoredShape = shape.ShallowClone();
        restoredShape.Tag = "!type:" + type;
        var restoredFixture = fixture.ShallowClone();
        restoredFixture["shape"] = restoredShape;
        return restoredFixture;
    }

    private static bool OnlyFields(MappingDataNode shape, params string[] fields)
    {
        foreach (var key in shape.Keys)
        {
            if (System.Array.IndexOf(fields, key) < 0)
                return false;
        }

        return true;
    }

    public void CopyTo(ISerializationManager serializationManager, Dictionary<string, Fixture> source, ref Dictionary<string, Fixture> target,
        IDependencyCollection dependencies, SerializationHookContext hookCtx, ISerializationContext? context = null)
    {
        target.Clear();

        foreach (var (id, fixture) in source)
        {
            var newFixture = serializationManager.CreateCopy(fixture, hookCtx, context);
            target.Add(id, newFixture);
        }
    }

    public DataNode Write(ISerializationManager serializationManager, Dictionary<string, Fixture> value, IDependencyCollection dependencies,
        bool alwaysWrite = false, ISerializationContext? context = null)
    {
        var seq = new MappingDataNode();

        if (value.Count == 0)
            return seq;

        if (context is EntitySerializer ctx)
        {
            // Don't serialize mapgrid fixtures because it's bloat and we'll just generate them at runtime.
            if (ctx.EntMan.HasComponent<MapGridComponent>(ctx.CurrentEntity))
                return seq;
        }

        foreach (var (id, fixture) in value)
        {
            seq.Add(id, serializationManager.WriteValue(fixture, alwaysWrite, context, notNullableOverride: true));
        }

        return seq;
    }
}
