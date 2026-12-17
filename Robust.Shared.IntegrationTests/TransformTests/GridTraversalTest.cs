using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.UnitTesting.Shared.TransformTests;

internal sealed class GridTraversalTest : RobustIntegrationTest
{
    [Test]
    public async Task RotatedGridTraversalUsesTheCurrentPoseAndTile()
    {
        using var server = StartServer();
        await server.WaitIdleAsync();
        var entities = server.ResolveDependency<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        await server.WaitAssertion(() =>
        {
            var map = maps.CreateMap(out var mapId);
            var grid = maps.CreateGridEntity(mapId);
            maps.SetTile(grid, Vector2i.Zero, new Tile(1));
            maps.SetTile(grid, new Vector2i(1, 0), new Tile(1));
            var parent = entities.GetComponent<TransformComponent>(grid);
            var uid = entities.SpawnEntity(null, new EntityCoordinates(grid, .5f, .5f));
            var body = entities.GetComponent<TransformComponent>(uid);

            foreach (var angle in new[] { 37, -71, 179 })
            {
                transforms.SetLocalPositionRotation(grid, new Vector2(50, angle), Angle.FromDegrees(angle), parent);
                var target = new Vector2(1.5f, .5f);
                var point = Vector2.Transform(target, parent.LocalMatrix);
                Assert.That(maps.CanStayOnGrid(map, grid, point, parent), Is.True);
                transforms.SetLocalPosition(uid, target);
                Assert.That(body.ParentUid, Is.EqualTo(grid.Owner));
                transforms.SetLocalPosition(uid, new Vector2(.5f, .5f));
            }

            maps.SetTile(grid, new Vector2i(1, 0), new Tile(0));
            transforms.SetLocalPosition(uid, new Vector2(1.5f, .5f));
            Assert.That(body.ParentUid, Is.EqualTo(map));
        });
    }

    [Test]
    public async Task GridIsolationChangesWhenAnotherGridMovesOrATileDisappears()
    {
        using var server = StartServer();
        await server.WaitIdleAsync();
        var entities = server.ResolveDependency<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        await server.WaitAssertion(() =>
        {
            var map = maps.CreateMap(out var mapId);
            var grid = maps.CreateGridEntity(mapId);
            for (var x = 0; x < 3; x++)
                maps.SetTile(grid, new Vector2i(x, 0), new Tile(1));

            var other = maps.CreateGridEntity(mapId);
            transforms.SetLocalPosition(other, new Vector2(10, 0));
            maps.SetTile(other, Vector2i.Zero, new Tile(1));

            var point = new Vector2(1.5f, 0.5f);
            Assert.That(maps.CanStayOnGrid(map, grid, point), Is.True);
            transforms.SetLocalPosition(other, Vector2.UnitX);
            Assert.That(maps.CanStayOnGrid(map, grid, point), Is.False);
            transforms.SetLocalPosition(other, new Vector2(10, 0));
            Assert.That(maps.CanStayOnGrid(map, grid, point), Is.True);

            maps.SetTile(grid, new Vector2i(1, 0), new Tile(0));
            Assert.That(maps.CanStayOnGrid(map, grid, point), Is.False);
        });
    }

    [Test]
    public async Task TestSpawnTraversal()
    {
        var server = StartServer();
        await server.WaitIdleAsync();

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var xforms = sEntMan.System<SharedTransformSystem>();
        var mapSys = sEntMan.System<MapSystem>();

        // Set up entities
        MapId mapId = default!;
        EntityUid map = default;
        EntityUid grid = default;
        Vector2 gridMapPos = default;
        await server.WaitPost(() =>
        {
            map = sEntMan.System<SharedMapSystem>().CreateMap(out mapId);
            var gridComp = mapSys.CreateGridEntity(mapId);
            grid = gridComp.Owner;
            mapSys.SetTile(grid, gridComp, Vector2i.Zero, new Tile(1));
            var gridCentre = new EntityCoordinates(grid, .5f, .5f);
             gridMapPos = xforms.ToMapCoordinates(gridCentre).Position;
        });

        for (int i = 0; i < 10; i++)
        {
            await server.WaitRunTicks(1);
        }

        await server.WaitPost(() =>
        {
            // Spawn an entity using map coordinates will get parented to the grid when spawning on the grid.
            var entity = sEntMan.SpawnEntity(null, new MapCoordinates(gridMapPos, mapId));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).MapUid, Is.EqualTo(map));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).GridUid, Is.EqualTo(grid));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).ParentUid, Is.EqualTo(grid));
            sEntMan.Deleted(entity);

            // Spawning using map entity coords will still parent to the grid when spawning on the grid.
            entity = sEntMan.SpawnEntity(null, new EntityCoordinates(map, gridMapPos));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).MapUid, Is.EqualTo(map));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).GridUid, Is.EqualTo(grid));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).ParentUid, Is.EqualTo(grid));
            sEntMan.Deleted(entity);

            // and using local grid coords also works.
            entity = sEntMan.SpawnEntity(null, new EntityCoordinates(grid, 0.5f, 0.5f));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).MapUid, Is.EqualTo(map));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).GridUid, Is.EqualTo(grid));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).ParentUid, Is.EqualTo(grid));
            sEntMan.Deleted(entity);

            // Spawning an entity far away from the grid will leave it parented to the map.
            entity = sEntMan.SpawnEntity(null, new MapCoordinates(new Vector2(100f, 100f), mapId));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).MapUid, Is.EqualTo(map));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).GridUid, Is.Null);
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).ParentUid, Is.EqualTo(map));
            sEntMan.Deleted(entity);

            entity = sEntMan.SpawnEntity(null, new EntityCoordinates(map, new Vector2(100f, 100f)));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).MapUid, Is.EqualTo(map));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).GridUid, Is.Null);
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).ParentUid, Is.EqualTo(map));
            sEntMan.Deleted(entity);

            entity = sEntMan.SpawnEntity(null, new EntityCoordinates(grid, 100f, 100f));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).MapUid, Is.EqualTo(map));
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).GridUid, Is.Null);
            Assert.That(sEntMan.GetComponent<TransformComponent>(entity).ParentUid, Is.EqualTo(map));
            sEntMan.Deleted(entity);
        });
    }
}

