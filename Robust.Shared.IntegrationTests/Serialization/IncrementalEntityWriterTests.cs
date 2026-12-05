using System;
using System.Linq;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.UnitTesting.Server;
using Robust.UnitTesting.Shared.EntitySerialization;

namespace Robust.UnitTesting.Shared.Serialization;

[TestFixture]
public sealed class IncrementalEntityWriterTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void OnlyIncrementalStartupReleasesConsumedComponentYaml(bool incremental)
    {
        var simulation = RobustServerSimulation.NewSimulation()
            .RegisterComponents(factory =>
            {
                factory.RegisterClass<MapSaveTileMapComponent>();
                factory.RegisterClass<YamlUidComponent>();
                factory.RegisterClass<LoadedMapComponent>();
            })
            .RegisterPrototypes(prototypes => prototypes.RegisterKind(typeof(TileAliasPrototype)))
            .InitializeInstance();
        var entities = simulation.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var tileDefinitions = simulation.Resolve<ITileDefinitionManager>();
        foreach (var id in new[] { "retention-space", "retention-solid" })
        {
            var definition = new TileDef();
            typeof(TileDef).GetProperty(nameof(TileDef.ID))!.SetValue(definition, id);
            tileDefinitions.Register(definition);
        }
        var grid = maps.CreateGridEntity(simulation.CreateMap().MapId);
        maps.SetTile(grid, new Vector2i(0, 0), new Tile(1));
        var serializer = new EntitySerializer(entities.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Grid, ExpectPreInit = false });
        serializer.SerializeEntityRecursive(grid.Owner);
        var deserializer = new EntityDeserializer(entities.EntitySysManager.DependencyCollection,
            serializer.Write(), DeserializationOptions.Default);
        Assert.That(deserializer.TryProcessData(), Is.True);
        foreach (var _ in deserializer.CreateEntitySteps(allowPostMapInit: true)) { }
        entities.System<SharedTransformSystem>().SetParent(deserializer.Result.Grids.Single().Owner, simulation.CreateMap().Uid);
        // Match MapLoaderSystem.MergeMaps: a grid adopted by an existing map
        // is no longer an orphan root in this deserialization result.
        deserializer.Result.Orphans.Remove(deserializer.Result.Grids.Single().Owner);
        var yaml = CaptureGridYaml(deserializer);
        if (incremental)
            foreach (var _ in deserializer.StartEntitySteps()) { }
        else
            deserializer.StartEntities();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.That(yaml.IsAlive, Is.EqualTo(!incremental),
            "A pending incremental map-init must not retain the consumed component tree; ordinary deserializer inspection remains supported.");
        var loaded = deserializer.Result.Grids.Single();
        Assert.That(maps.GetTileRef(loaded, loaded.Comp, Vector2i.Zero).Tile, Is.EqualTo(new Tile(1)));
        GC.KeepAlive(deserializer);
        GC.KeepAlive(serializer);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CaptureGridYaml(EntityDeserializer deserializer) =>
        new(deserializer.Entities.Values.First(value => value.Components?.ContainsKey("MapGrid") == true).Components!["MapGrid"]);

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

