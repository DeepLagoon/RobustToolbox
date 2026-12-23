using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Collections.Generic;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Reflection;
using System.Text.Json;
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
    [TestCase(false)]
    [TestCase(true)]
    public void MapInitReachesNewDescendantsOfInitializedEntities(bool incremental)
    {
        var entities = Simulation().Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var map = maps.CreateMap(out var id, runMapInit: false);
        var grid = maps.CreateGridEntity(id).Owner;
        var parent = entities.SpawnEntity(null, new EntityCoordinates(grid, 0, 0));
        // A saved grid and its contents can already have received MapInit before editing.
        foreach (var uid in new[] { grid, parent })
            entities.RunMapInit(uid, entities.GetComponent<MetaDataComponent>(uid));

        var child = entities.SpawnEntity(null, new EntityCoordinates(parent, 0, 0));
        var meta = entities.GetComponent<MetaDataComponent>(child);
        Assert.That(meta.EntityLifeStage, Is.EqualTo(EntityLifeStage.Initialized));

        if (incremental)
        {
            var steps = maps.InitializeMapSteps(map).ToArray();
            Assert.That(steps, Is.EqualTo(new[] { map, grid, parent, child }),
                "Restored entities must also give the incremental loader a chance to yield.");
            Assert.That(meta.EntityPaused, Is.True);
        }
        else
        {
            maps.InitializeMap(id);
            Assert.That(meta.EntityPaused, Is.False);
        }

        Assert.That(meta.EntityLifeStage, Is.EqualTo(EntityLifeStage.MapInitialized));
    }

    [Test]
    public void GridLoadDoesNotAllocateProcessWideSerializerTables()
    {
        var em = Simulation().Resolve<IEntityManager>();
        var context = new EntityDeserializer(em.EntitySysManager.DependencyCollection, new(), DeserializationOptions.Default);
        var provider = context.SerializerProvider;
        foreach (var field in new[] { "_typeNodeSerializersArray", "_typeSerializersArray" })
        {
            var table = (Array) provider.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(provider)!;
            Assert.That(table.Length, Is.Zero, field);
        }
    }

    [Test]
    public void CoreComponentSerializedFieldContract()
    {
        string[] Fields(Type type)
        {
            var names = new List<string>();
            for (var current = type; current != null; current = current.BaseType)
                foreach (var member in current.GetMembers(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (member.GetCustomAttributes(false).Any(a => a is DataFieldAttribute or IncludeDataFieldAttribute))
                        names.Add(member.Name);
            names.Sort(StringComparer.Ordinal); return names.ToArray();
        }
        Assert.That(Fields(typeof(MetaDataComponent)), Is.EquivalentTo(new[] { "_entityName", "_entityDescription", "_netSync" }));
        Assert.That(Fields(typeof(TransformComponent)), Is.EquivalentTo(new[] { "_parent", "_localPosition", "_localRotation", "_noLocalRotation", "_anchored", "GridTraversal", "_netSync" }));
        Assert.That(typeof(ISerializationHooks).IsAssignableFrom(typeof(MetaDataComponent)), Is.False);
        Assert.That(typeof(ISerializationHooks).IsAssignableFrom(typeof(TransformComponent)), Is.False);
    }

    [TestCase(false), TestCase(true)]
    public void CoreReadsResetAbsentFieldsAndPreserveRuntimeIdentity(bool inPlace)
    {
        var simulation = Simulation(); var em = simulation.Resolve<IEntityManager>();
        var root = em.SpawnEntity(null, new EntityCoordinates(simulation.CreateMap().Uid, 2,3));
        em.System<MetaDataSystem>().SetEntityName(root, "include metadata in snapshot");
        var serializer = new EntitySerializer(em.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Entity, ExpectPreInit = false });
        serializer.SerializeEntityRecursive(root);
        var load = new EntityDeserializer(em.EntitySysManager.DependencyCollection, serializer.Write(), DeserializationOptions.Default)
            { ReadCoreComponentsInPlace = inPlace };
        Assert.That(load.TryProcessData(), Is.True);
        var data = load.YamlEntities.Values.Single();
        Assert.That(data.Components, Does.ContainKey("MetaData"));
        data.Components!["MetaData"].Clear(); data.Components["Transform"].Clear();
        using var steps = load.CreateEntitySteps(allowPostMapInit: true).GetEnumerator();
        Assert.That(steps.MoveNext(), Is.True); Assert.That(steps.Current, Is.EqualTo(GridLoadPhase.Allocate));
        var uid = load.Result.Entities.Single(); var meta = em.GetComponent<MetaDataComponent>(uid);
        var transform = em.GetComponent<TransformComponent>(uid); var net = meta.NetEntity; var components = meta.NetComponents;
        meta._entityName = "stale"; meta._entityDescription = "stale"; meta.NetSyncEnabled = false;
        transform._localPosition = new System.Numerics.Vector2(77,99); transform._localRotation = new Angle(.5);
        transform._noLocalRotation = true; transform._anchored = true; transform.GridTraversal = false; transform.NetSyncEnabled = false;
        while (steps.MoveNext()) { }
        Assert.Multiple(() =>
        {
            Assert.That(em.GetComponent<MetaDataComponent>(uid), Is.SameAs(meta));
            Assert.That(em.GetComponent<TransformComponent>(uid), Is.SameAs(transform));
            Assert.That(meta._entityName, Is.Null); Assert.That(meta._entityDescription, Is.Null);
            Assert.That(meta.NetSyncEnabled, Is.True); Assert.That(transform.NetSyncEnabled, Is.True);
            Assert.That(meta.NetEntity, Is.EqualTo(net)); Assert.That(meta.NetComponents, Is.SameAs(components));
            Assert.That(transform._parent, Is.EqualTo(EntityUid.Invalid));
            Assert.That(transform._localPosition, Is.EqualTo(System.Numerics.Vector2.Zero));
            Assert.That(transform._localRotation, Is.EqualTo(Angle.Zero));
            Assert.That(transform._noLocalRotation, Is.False); Assert.That(transform._anchored, Is.False);
            Assert.That(transform.GridTraversal, Is.True);
            Assert.That(meta.Owner, Is.EqualTo(uid)); Assert.That(transform.Owner, Is.EqualTo(uid));
        });
    }

    [Test, Explicit("Short same-process component deserialization CPU/allocation comparison.")]
    public void CoreComponentReadAllocationMeasurement()
    {
        var simulation = Simulation(); var em = simulation.Resolve<IEntityManager>();
        var root = em.SpawnEntity(null, new EntityCoordinates(simulation.CreateMap().Uid, 1,2));
        var metadata = em.System<MetaDataSystem>(); metadata.SetEntityName(root, "root");
        const int children = 4096;
        for (var i = 0; i < children; i++)
        {
            var child = em.SpawnEntity(null, new EntityCoordinates(root,i%16,i/16));
            metadata.SetEntityName(child,"item-"+i); metadata.SetEntityDescription(child,"saved description-"+i);
        }
        var serializer = new EntitySerializer(em.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Entity, ExpectPreInit = false });
        serializer.SerializeEntityRecursive(root); var source = serializer.Write();
        var results = new List<object>();
        for (var run = -6; run < 12; run++)
        {
            var inPlace = run < 0 ? run % 2 != 0 : run%4 is 1 or 2;
            var load = new EntityDeserializer(em.EntitySysManager.DependencyCollection,source.Copy(),DeserializationOptions.Default)
                { ReadCoreComponentsInPlace = inPlace };
            Assert.That(load.TryProcessData(), Is.True);
            using var steps = load.CreateEntitySteps(allowPostMapInit: true).GetEnumerator();
            // Allocation of world IDs and lookup tables is identical for both paths
            // and grows at different UID thresholds. Measure component reading alone.
            for (var i = 0; i <= children; i++)
            {
                Assert.That(steps.MoveNext(), Is.True);
                Assert.That(steps.Current, Is.EqualTo(GridLoadPhase.Allocate));
            }
            GC.Collect();
            var bytes = GC.GetAllocatedBytesForCurrentThread(); var watch = Stopwatch.StartNew();
            while (steps.MoveNext()) { }
            watch.Stop(); bytes = GC.GetAllocatedBytesForCurrentThread()-bytes;
            Assert.That(load.Result.Entities.Count, Is.EqualTo(children + 1));
            foreach (var uid in load.Result.Entities)
            {
                var meta = em.GetComponent<MetaDataComponent>(uid);
                Assert.That(meta._entityName, Is.Not.Null);
                Assert.That(em.GetComponent<TransformComponent>(uid).Owner, Is.EqualTo(uid));
            }
            if (run >= 0) results.Add(new { run, inPlace, bytes, ms=watch.Elapsed.TotalMilliseconds });
            foreach (var uid in load.Result.Entities) if (em.EntityExists(uid)) em.DeleteEntity(uid);
        }
        var json = JsonSerializer.Serialize(results,new JsonSerializerOptions { WriteIndented=true });
        TestContext.Out.WriteLine(json);
        var output=Environment.GetEnvironmentVariable("DEEPLAGOON_CORE_READ_BENCH_OUTPUT");
        if (!string.IsNullOrEmpty(output)) File.WriteAllText(output,json);
    }

    [TestCase(false), TestCase(true)]
    public void CoreReadsPreservePrototypeDefaultsOverridesAndParentReferences(bool inPlace)
    {
        var simulation = Simulation();
        var em = simulation.Resolve<IEntityManager>();
        var prototypes = simulation.Resolve<IPrototypeManager>();
        prototypes.LoadString("- type: entity\n  id: CoreReadDefaultsTest\n  components:\n  - type: Transform\n    gridTraversal: false\n");
        prototypes.ResolveResults();
        var root = em.SpawnEntity("CoreReadDefaultsTest", new EntityCoordinates(simulation.CreateMap().Uid, 2, 3));
        var child = em.SpawnEntity("CoreReadDefaultsTest", new EntityCoordinates(root, 4, 5));
        var meta = em.GetComponent<MetaDataComponent>(child);
        meta._entityName = "saved name";
        meta._entityDescription = "saved description";
        meta.NetSyncEnabled = false;
        var transform = em.GetComponent<TransformComponent>(child);
        em.GetComponent<TransformComponent>(root)._localRotation = new Angle(.75);
        transform._noLocalRotation = true;
        transform.NetSyncEnabled = false;
        var serializer = new EntitySerializer(em.EntitySysManager.DependencyCollection,
            new SerializationOptions { Category = FileCategory.Entity, ExpectPreInit = false });
        serializer.SerializeEntityRecursive(root);
        var load = new EntityDeserializer(em.EntitySysManager.DependencyCollection, serializer.Write(), DeserializationOptions.Default)
            { ReadCoreComponentsInPlace = inPlace };
        Assert.That(load.TryProcessData(), Is.True);
        foreach (var _ in load.CreateEntitySteps(allowPostMapInit: true)) { }
        var restoredRoot = load.UidMap[serializer.YamlUidMap[root]];
        var restoredChild = load.UidMap[serializer.YamlUidMap[child]];
        var restoredMeta = em.GetComponent<MetaDataComponent>(restoredChild);
        var restoredTransform = em.GetComponent<TransformComponent>(restoredChild);
        Assert.Multiple(() =>
        {
            Assert.That(restoredMeta._entityName, Is.EqualTo("saved name"));
            Assert.That(restoredMeta._entityDescription, Is.EqualTo("saved description"));
            Assert.That(restoredMeta.NetSyncEnabled, Is.False);
            Assert.That(restoredTransform.NetSyncEnabled, Is.False);
            Assert.That(restoredTransform._localPosition, Is.EqualTo(new System.Numerics.Vector2(4, 5)));
            Assert.That(restoredTransform._localRotation, Is.EqualTo(Angle.Zero));
            Assert.That(em.GetComponent<TransformComponent>(restoredRoot)._localRotation, Is.EqualTo(new Angle(.75)));
            Assert.That(restoredTransform._noLocalRotation, Is.True);
            Assert.That(restoredTransform.GridTraversal, Is.False);
            Assert.That(restoredTransform.ParentUid, Is.EqualTo(restoredRoot));
        });
    }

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
