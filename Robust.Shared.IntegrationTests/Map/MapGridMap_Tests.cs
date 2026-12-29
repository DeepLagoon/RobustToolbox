using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Map;

[TestFixture]
internal sealed class MapGridMap_Tests
{
    [Test]
    public void TryFindGridAtFallsBackToMapEvenWithoutGridTree()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var map = maps.GetMapOrInvalid(sim.CreateMap().MapId);

        Assert.That(maps.TryFindGridAt(map, default, out _, out _), Is.False);
        var mapGrid = entities.AddComponent<MapGridComponent>(map);
        Assert.That(maps.TryFindGridAt(map, default, out var found, out var grid), Is.True);
        Assert.That(found, Is.EqualTo(map));
        Assert.That(grid, Is.SameAs(mapGrid));

        entities.RemoveComponent<GridTreeComponent>(map);
        Assert.That(maps.TryFindGridAt(map, default, out found, out grid), Is.True);
        Assert.That(found, Is.EqualTo(map));
        Assert.That(grid, Is.SameAs(mapGrid));
    }

    /// <summary>
    /// Asserts FindGrids only returns the map once.
    /// </summary>
    [Test]
    public void FindGrids()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();

        var entManager = sim.Resolve<IEntityManager>();
        var mapSystem = entManager.System<SharedMapSystem>();

        var mapId = sim.CreateMap().MapId;
        List<Entity<MapGridComponent>> grids = [];
        mapSystem.FindGridsIntersecting(mapId, Box2.UnitCentered, ref grids);
        Assert.That(grids, Is.Empty);

        entManager.AddComponent<MapGridComponent>(mapSystem.GetMapOrInvalid(mapId));
        mapSystem.FindGridsIntersecting(mapId, Box2.UnitCentered, ref grids);
        Assert.That(grids, Has.Count.EqualTo(1));
    }

    /// <summary>
    /// Asserts that adding <see cref="MapGridComponent"/> to an existing map with a grid on it doesn't explode.
    /// </summary>
    [Test]
    public void AddGridCompToMap()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();

        var entManager = sim.Resolve<IEntityManager>();
        var mapSystem = entManager.System<SharedMapSystem>();

        var mapId = sim.CreateMap().MapId;
        mapSystem.CreateGridEntity(mapId);

        Assert.DoesNotThrow(() =>
        {
            entManager.AddComponent<MapGridComponent>(mapSystem.GetMapOrInvalid(mapId));
            entManager.TickUpdate(0.016f, false);
        });

        mapSystem.DeleteMap(mapId);
    }
}
