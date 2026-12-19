using System.IO;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.ContentPack;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Shared.EntitySerialization;

[TestFixture]
public sealed class LegacyFixtureShapeGridTests : RobustIntegrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task SavedGridKeepsEquipmentGeometryAcrossReloads(bool removeTags)
    {
        var server = StartServer(new ServerIntegrationOptions
        {
            Pool = false,
            ExtraPrototypes = "- type: testTileDef\n  id: space\n- type: testTileDef\n  id: floor",
        });
        await server.WaitIdleAsync();
        var entities = server.EntMan;
        var maps = server.System<SharedMapSystem>();
        var loader = server.System<MapLoaderSystem>();
        var fixtures = server.System<FixtureSystem>();
        var resources = server.ResolveDependency<IResourceManagerInternal>();
        var serialization = server.ResolveDependency<ISerializationManager>();
        SerializationTestHelper.LoadTileDefs(server.ProtoMan, server.ResolveDependency<ITileDefinitionManager>(), "space");
        var tile = new Tile(server.ProtoMan.Index<TileDef>("floor").TileId);
        MapId map = default;
        EntityUid grid = default;
        var expected = new Dictionary<string, string>();
        string saved = "";

        await server.WaitAssertion(() =>
        {
            maps.CreateMap(out map);
            grid = maps.CreateGridEntity(map);
            maps.SetTile((grid, entities.GetComponent<MapGridComponent>(grid)), Robust.Shared.Maths.Vector2i.Zero, tile);
            var polygon = serialization.Read<PolygonShape>(new MappingDataNode
            {
                { "radius", new ValueDataNode("0.02") },
                { "vertices", new SequenceDataNode("-0.45,-0.3", "0.45,-0.3", "0.45,0.3", "-0.45,0.3") },
            }, notNullableOverride: true);
            foreach (var (id, shape) in new (string, IPhysShape)[]
                     {
                         ("polygon", polygon),
                         ("circle", new PhysShapeCircle(0.35f, new Vector2(0.25f, -0.75f))),
                     })
            {
                var entity = entities.SpawnEntity(null, new EntityCoordinates(grid, 0.5f, 0.5f));
                entities.EnsureComponent<PhysicsComponent>(entity);
                fixtures.CreateFixture(entity, id, new Fixture(shape, 4, 8, false));
                var fixture = entities.GetComponent<FixturesComponent>(entity).Fixtures[id];
                expected[id] = serialization.WriteValue(fixture, alwaysWrite: true, notNullableOverride: true).ToString();
            }
            using var writer = new StringWriter();
            Assert.That(loader.TrySaveGrid(grid, writer), Is.True);
            saved = writer.ToString();
            Assert.That(saved, Does.Contain("!type:PolygonShape").And.Contain("!type:PhysShapeCircle"));
            maps.DeleteMap(map);
        });

        if (removeTags)
            saved = saved.Replace("!type:PolygonShape", "").Replace("!type:PhysShapeCircle", "");

        // The first pass repairs the historical save; the second reads the normal, newly saved format.
        for (var pass = 0; pass < 2; pass++)
        {
            var path = new ResPath($"legacy-fixtures-{removeTags}-{pass}.yml");
            resources.MountString(path.ToString(), saved);
            await server.WaitAssertion(() =>
            {
                maps.CreateMap(out map);
                Assert.That(loader.TryLoadGrid(map, path, out var loaded), Is.True);
                Assert.That(loaded, Is.Not.Null);
                var found = new HashSet<string>();
                foreach (var component in entities.EntityQuery<FixturesComponent>())
                {
                    if (entities.GetComponent<TransformComponent>(component.Owner).GridUid != loaded!.Value.Owner)
                        continue;
                    foreach (var (id, fixture) in component.Fixtures)
                    {
                        if (!expected.TryGetValue(id, out var data))
                            continue;
                        Assert.That(found.Add(id), Is.True, "Equipment must not be duplicated during loading");
                        Assert.That(serialization.WriteValue(fixture, alwaysWrite: true, notNullableOverride: true).ToString(), Is.EqualTo(data));
                    }
                }
                Assert.That(found, Is.EquivalentTo(expected.Keys));
                using var writer = new StringWriter();
                Assert.That(loader.TrySaveGrid(loaded!.Value.Owner, writer), Is.True);
                saved = writer.ToString();
                Assert.That(saved, Does.Contain("!type:PolygonShape").And.Contain("!type:PhysShapeCircle"));
                maps.DeleteMap(map);
            });
        }
    }
}
