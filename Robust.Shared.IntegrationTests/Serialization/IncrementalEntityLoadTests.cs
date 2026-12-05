using System;
using System.IO;
using System.Linq;
using System.Threading;
using Moq;
using NUnit.Framework;
using Robust.Shared.EntitySerialization;
using Robust.Shared.EntitySerialization.Components;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;
using Robust.Shared.Reflection;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;
using Robust.Shared.Timing;
using Robust.UnitTesting.Server;
using Robust.UnitTesting.Shared.EntitySerialization;

namespace Robust.UnitTesting.Shared.Serialization;

[TestFixture]
public sealed class IncrementalEntityLoadTests
{
    [Test]
    public void CancelledGridParserReportsPendingWorkWithoutAllocatingWorldEntities()
    {
        var simulation = Simulation();
        var entities = simulation.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var source = maps.CreateGridEntity(simulation.CreateMap().MapId);
        var serializer = new EntitySerializer(entities.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Grid, ExpectPreInit = false });
        serializer.SerializeEntityRecursive(source.Owner);
        using var writer = new StringWriter();
        new YamlDotNet.RepresentationModel.YamlStream(new YamlDotNet.RepresentationModel.YamlDocument(serializer.Write().ToYaml())).Save(writer, false);
        var staging = maps.CreateMap(out var mapId, runMapInit: false);
        maps.SetPaused(mapId, true);
        using var reader = new GatedReader(writer.ToString());
        using var load = entities.System<MapLoaderSystem>().BeginIncrementalGridLoad(mapId, () => reader, allowPostMapInit: true);
        try
        {
            Assert.That(load.MoveNext(), Is.True);
            Assert.That(SpinWait.SpinUntil(() => reader.Waiting, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(load.IsReading, Is.True);
            load.Dispose();
            Assert.That(load.IsReading, Is.True, "Disposal cannot pretend the isolated parser has stopped.");
            Assert.That(load.Entities, Is.Empty);
            Assert.That(entities.GetComponent<TransformComponent>(staging).ChildCount, Is.Zero);
            Assert.Throws<ObjectDisposedException>(() => load.MoveNext());
        }
        finally { reader.Release.Set(); }
        Assert.That(SpinWait.SpinUntil(() => !load.IsReading, TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(load.Entities, Is.Empty);
        Assert.That(entities.Deleted(source.Owner), Is.False);
        Assert.That(entities.GetComponent<TransformComponent>(staging).ChildCount, Is.Zero);
    }

    private sealed class GatedReader(string text) : StringReader(text)
    {
        public readonly ManualResetEventSlim Release = new(false);
        private int _waiting;
        public bool Waiting => Volatile.Read(ref _waiting) != 0;
        private void Enter()
        {
            Volatile.Write(ref _waiting, 1);
            if (!Release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Parser gate timed out.");
        }
        public override int Read() { Enter(); return base.Read(); }
        public override int Read(char[] buffer, int index, int count) { Enter(); return base.Read(buffer, index, count); }
        public override int Read(Span<char> buffer) { Enter(); return base.Read(buffer); }
    }

    private static ISimulation Simulation() => RobustServerSimulation.NewSimulation()
        .RegisterEntitySystems(systems => systems.LoadExtraSystemType<MapLoaderSystem>())
        .RegisterPrototypes(prototypes => prototypes.RegisterKind(typeof(TileAliasPrototype)))
        .RegisterComponents(factory =>
        {
            factory.RegisterClass<MapSaveTileMapComponent>(); factory.RegisterClass<YamlUidComponent>(); factory.RegisterClass<LoadedMapComponent>();
            factory.RegisterClass<IncrementalLoadClockComponent>();
            var reflection = Mock.Get(IoCManager.Resolve<IReflectionManager>());
            var known = reflection.Object.FindTypesWithAttribute<ImplicitDataDefinitionForInheritorsAttribute>().ToArray();
            reflection.Setup(manager => manager.FindTypesWithAttribute<ImplicitDataDefinitionForInheritorsAttribute>())
                .Returns(known.Append(typeof(IncrementalLoadClockComponent)));
        }).InitializeInstance();

    private static string Snapshot(IEntityManager entities, EntityUid root)
    {
        var serializer = new EntitySerializer(entities.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Entity, ExpectPreInit = false });
        serializer.SerializeEntityRecursive(root);
        using var writer = new StringWriter();
        new YamlDotNet.RepresentationModel.YamlStream(new YamlDotNet.RepresentationModel.YamlDocument(serializer.Write().ToYaml())).Save(writer, false);
        return writer.ToString();
    }

    private static void Finish(MapLoaderSystem.IncrementalEntityLoad load)
    {
        var iterations = 0;
        while (load.MoveNext())
        {
            if (load.Phase == GridLoadPhase.Read) Thread.Yield();
            if (++iterations > 2000000) Assert.Fail("Incremental entity loader did not finish.");
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void LiveGraphRoundTripsPausedAndPublishesOnlyAfterCompletion(bool onGrid)
    {
        var simulation = Simulation(); var entities = simulation.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>(); var transforms = entities.System<SharedTransformSystem>();
        var world = simulation.CreateMap();
        var root = entities.SpawnEntity(null, new EntityCoordinates(world.Uid, 2, 3));
        var child = entities.SpawnEntity(null, new EntityCoordinates(root, 1, 2));
        var yaml = Snapshot(entities, root);
        var staging = maps.CreateMap(out var mapId, runMapInit: false); maps.SetPaused(mapId, true);
        EntityUid? stagingGrid = onGrid ? maps.CreateGridEntity(mapId).Owner : null;
        if (stagingGrid is { } floorGrid)
        {
            var definitions = simulation.Resolve<ITileDefinitionManager>();
            foreach (var id in new[] { "storage-space", "storage-floor" })
            {
                var definition = new TileDef();
                typeof(TileDef).GetProperty(nameof(TileDef.ID))!.SetValue(definition, id);
                definitions.Register(definition);
            }
            maps.SetTile(floorGrid, entities.GetComponent<MapGridComponent>(floorGrid), Vector2i.Zero, new Tile(1));
        }
        using var load = entities.System<MapLoaderSystem>().BeginIncrementalEntityLoad(mapId, () => new StringReader(yaml), stagingParent: stagingGrid);
        Assert.That(load.Root, Is.Null);
        Finish(load);
        Assert.That(load.Entities, Has.Count.EqualTo(2));
        var restored = load.Root!.Value;
        Assert.That(entities.GetComponent<TransformComponent>(restored).ParentUid, Is.EqualTo(stagingGrid ?? staging));
        Assert.That(entities.GetComponent<TransformComponent>(restored).ChildCount, Is.EqualTo(1));
        Assert.That(load.Entities.All(uid => entities.GetComponent<MetaDataComponent>(uid).EntityPaused), Is.True);
        Assert.That(maps.IsPaused(mapId), Is.True);
        transforms.SetParent(restored, world.Uid);
        Assert.That(entities.GetComponent<MetaDataComponent>(restored).EntityPaused, Is.False);
        Assert.That(entities.Deleted(root), Is.False);
        Assert.That(entities.Deleted(child), Is.False);
    }

    [TestCase(GridLoadPhase.Allocate)]
    [TestCase(GridLoadPhase.Components)]
    [TestCase(GridLoadPhase.Startup)]
    public void CancellationCleansPartialAllocationsAndRetainsSource(GridLoadPhase cancelAt)
    {
        var simulation = Simulation(); var entities = simulation.Resolve<IEntityManager>(); var maps = entities.System<SharedMapSystem>();
        var root = entities.SpawnEntity(null, new EntityCoordinates(simulation.CreateMap().Uid, 0, 0));
        var parent = root;
        for (var i = 0; i < 16; i++) parent = entities.SpawnEntity(null, new EntityCoordinates(parent, 0, 0));
        var yaml = Snapshot(entities, root);
        var staging = maps.CreateMap(out var mapId, runMapInit: false); maps.SetPaused(mapId, true);
        using var load = entities.System<MapLoaderSystem>().BeginIncrementalEntityLoad(mapId, () => new StringReader(yaml));
        var iterations = 0;
        while (load.MoveNext() && load.Phase != cancelAt)
        { Thread.Yield(); if (++iterations > 2000000) Assert.Fail("Requested cancellation phase was not reached."); }
        var allocated = load.Entities.ToArray();
        Assert.That(allocated, Is.Not.Empty);
        foreach (var _ in load.CleanupSteps()) { }
        Assert.That(allocated.All(entities.Deleted), Is.True);
        Assert.That(entities.GetComponent<TransformComponent>(staging).ChildCount, Is.Zero);
        Assert.That(entities.Deleted(root), Is.False);
        Assert.Throws<ObjectDisposedException>(() => load.MoveNext());
    }

    [Test]
    public void RejectsOversizedSnapshotBeforeAllocatingEntities()
    {
        var simulation = Simulation(); var entities = simulation.Resolve<IEntityManager>(); var maps = entities.System<SharedMapSystem>();
        var root = entities.SpawnEntity(null, new EntityCoordinates(simulation.CreateMap().Uid, 0, 0));
        entities.SpawnEntity(null, new EntityCoordinates(root, 0, 0));
        var yaml = Snapshot(entities, root);
        var staging = maps.CreateMap(out var mapId, runMapInit: false); maps.SetPaused(mapId, true);
        using var load = entities.System<MapLoaderSystem>().BeginIncrementalEntityLoad(mapId, () => new StringReader(yaml), maximumEntities: 1);
        Assert.Throws<InvalidDataException>(() => Finish(load));
        Assert.That(load.Entities, Is.Empty);
        Assert.That(entities.GetComponent<TransformComponent>(staging).ChildCount, Is.Zero);
    }

    [Test]
    public void OffsetTimerPreservesRemainingDurationAcrossIncrementalTicks()
    {
        var simulation = Simulation(); var entities = simulation.Resolve<IEntityManager>(); var maps = entities.System<SharedMapSystem>();
        var now = TimeSpan.FromSeconds(10);
        Mock.Get(simulation.Resolve<IGameTiming>()).SetupGet(t => t.CurTime).Returns(() => now);
        var world = simulation.CreateMap();
        if (!maps.IsInitialized(world.MapId)) maps.InitializeMap(world.MapId);
        var root = entities.SpawnEntity(null, new EntityCoordinates(world.Uid, 0, 0));
        entities.AddComponent<IncrementalLoadClockComponent>(root).Deadline = now + TimeSpan.FromSeconds(42);
        var yaml = Snapshot(entities, root);
        now = TimeSpan.FromSeconds(1000);
        var staging = maps.CreateMap(out var mapId, runMapInit: false); maps.SetPaused(mapId, true);
        using var load = entities.System<MapLoaderSystem>().BeginIncrementalEntityLoad(mapId, () => new StringReader(yaml));
        var iterations = 0;
        while (load.MoveNext())
        {
            if (load.Phase == GridLoadPhase.Read) Thread.Yield();
            else now += TimeSpan.FromSeconds(1);
            if (++iterations > 2000000) Assert.Fail("Timer snapshot did not finish loading.");
        }
        var restored = load.Root!.Value;
        var metadata = entities.GetComponent<MetaDataComponent>(restored);
        Assert.That(metadata.PauseTime, Is.Not.Null);
        Assert.That(entities.GetComponent<IncrementalLoadClockComponent>(restored).Deadline - metadata.PauseTime!.Value,
            Is.EqualTo(TimeSpan.FromSeconds(42)));
    }

    [Test]
    public void RejectsGridSnapshotBeforeAllocatingEntities()
    {
        var simulation = Simulation(); var entities = simulation.Resolve<IEntityManager>(); var maps = entities.System<SharedMapSystem>();
        var grid = maps.CreateGridEntity(simulation.CreateMap().MapId);
        var serializer = new EntitySerializer(entities.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Grid, ExpectPreInit = false });
        serializer.SerializeEntityRecursive(grid.Owner);
        using var writer = new StringWriter();
        new YamlDotNet.RepresentationModel.YamlStream(new YamlDotNet.RepresentationModel.YamlDocument(serializer.Write().ToYaml())).Save(writer, false);
        maps.CreateMap(out var mapId, runMapInit: false); maps.SetPaused(mapId, true);
        using var load = entities.System<MapLoaderSystem>().BeginIncrementalEntityLoad(mapId, () => new StringReader(writer.ToString()));
        Assert.Throws<InvalidDataException>(() => Finish(load));
        Assert.That(load.Entities, Is.Empty);
    }

    [Test]
    public void ExplicitRuntimeWriterDoesNotChangeOrdinaryMapSavePolicyOrAcceptGrids()
    {
        var simulation = Simulation(); var entities = simulation.Resolve<IEntityManager>();
        var prototypes = simulation.Resolve<IPrototypeManager>();
        prototypes.LoadString("- type: entity\n  id: RuntimeOnlyStorageTest\n  save: false\n");
        prototypes.ResolveResults();
        var world = simulation.CreateMap();
        var root = entities.SpawnEntity("RuntimeOnlyStorageTest", new EntityCoordinates(world.Uid, 0, 0));
        var outside = entities.SpawnEntity(null, new EntityCoordinates(world.Uid, 1, 0));
        var unapprovedChild = entities.SpawnEntity(null, new EntityCoordinates(root, 0, 0));
        entities.AddComponent<IncrementalLoadClockComponent>(root).LinkedEntity = outside;
        var serializer = new EntitySerializer(entities.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Entity, ErrorOnOrphan = false, MissingEntityBehaviour = MissingEntityBehaviour.Ignore });
        var approved = new System.Collections.Generic.HashSet<EntityUid> { root };
        serializer.OnIsSerializeable += (Entity<MetaDataComponent> entity, ref bool allowed) => allowed &= approved.Contains(entity.Owner);
        Assert.That(serializer.IsSerializable(root), Is.False);
        Assert.Throws<ArgumentException>(() => serializer.SerializeRuntimeEntity(root, new System.Collections.Generic.HashSet<EntityUid>()));
        serializer.SerializeRuntimeEntity(root, approved);
        Assert.That(serializer.EntityData, Has.Count.EqualTo(1));
        Assert.That(serializer.YamlUidMap.ContainsKey(outside), Is.False, "An external typed reference cannot auto-include another object.");
        Assert.That(serializer.YamlUidMap.ContainsKey(unapprovedChild), Is.False, "An unapproved child cannot enter a direct runtime capture.");
        Assert.That(serializer.IsSerializable(root), Is.False);
        Assert.That(prototypes.Index<EntityPrototype>("RuntimeOnlyStorageTest").MapSavable, Is.False);
        Assert.Throws<ArgumentException>(() => serializer.SerializeRuntimeEntity(world.Uid, new System.Collections.Generic.HashSet<EntityUid> { world.Uid }));
    }
}

[RegisterComponent]
public sealed partial class IncrementalLoadClockComponent : Component
{
    [DataField] public EntityUid? LinkedEntity;
    [DataField(customTypeSerializer: typeof(TimeOffsetSerializer))]
    public TimeSpan Deadline;
}
