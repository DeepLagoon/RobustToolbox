using System.Linq;
using NUnit.Framework;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Serialization;

[TestFixture]
public sealed class IncrementalEntityWriterTests
{
    [Test]
    public void GridChunksHaveTheSameDataAsTheOrdinaryWriterAndCancellationDoesNotMutateWorld()
    {
        var simulation = RobustServerSimulation.NewSimulation()
            .RegisterComponents(factory =>
            {
                factory.RegisterClass<MapSaveTileMapComponent>();
                factory.RegisterClass<YamlUidComponent>();
                factory.RegisterClass<LoadedMapComponent>();
            })
            .InitializeInstance();
        var entities = simulation.Resolve<IEntityManager>();
        var map = entities.System<SharedMapSystem>();
        var grid = map.CreateGridEntity(simulation.CreateMap().MapId);
        for (var x = 0; x < 8; x++) map.SetTile(grid, new Vector2i(x * 16, 0), new Tile(1));
        var serialization = simulation.Resolve<ISerializationManager>();
        var serializer = new EntitySerializer(entities.EntitySysManager.DependencyCollection, new SerializationOptions { Category = FileCategory.Grid, ExpectPreInit = false });
        var expected = serialization.WriteValueAs<MappingDataNode>(typeof(MapGridComponent), grid.Comp, alwaysWrite: true, context: serializer);
        using (var cancelled = serializer.PrepareGridComponentSteps(grid.Owner).GetEnumerator())
            Assert.That(cancelled.MoveNext(), Is.True);
        Assert.That(grid.Comp.ChunkCount, Is.EqualTo(8));
        Assert.That(serializer.CurrentEntity, Is.Null);
        Assert.That(serializer.CurrentComponent, Is.Null);
        var advances = serializer.PrepareGridComponentSteps(grid.Owner).Count();
        Assert.That(advances, Is.EqualTo(9));
        serializer.SerializeEntityRecursive(grid.Owner);
        var components = serializer.EntityData[serializer.GetYamlUid(grid.Owner)].Node.Get<SequenceDataNode>("components");
        var actual = components.Cast<MappingDataNode>().Single(node => node.Get<ValueDataNode>("type").Value == "MapGrid");
        actual.Remove("type");
        Assert.That(actual.Equals(expected), Is.True);
        Assert.That(grid.Comp.ChunkCount, Is.EqualTo(8));
    }
}

