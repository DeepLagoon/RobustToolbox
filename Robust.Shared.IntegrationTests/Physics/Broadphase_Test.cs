using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Reflection;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
internal sealed class Broadphase_Test
{
    /// <summary>
    /// Tests that spawned static ents properly collide with entities in range.
    /// </summary>
    [Test]
    public void TestStaticSpawn()
    {
        var sim = RobustServerSimulation
            .NewSimulation()
            .InitializeInstance();

        var entManager = sim.Resolve<IEntityManager>();
        var fixtureSystem = entManager.System<FixtureSystem>();
        var physicsSystem = entManager.System<SharedPhysicsSystem>();

        var (mapEnt, mapId) = sim.CreateMap();

        var dynamicEnt = entManager.SpawnAtPosition(null, new EntityCoordinates(mapEnt, Vector2.Zero));
        var dynamicBody = entManager.AddComponent<PhysicsComponent>(dynamicEnt);
        physicsSystem.SetBodyType(dynamicEnt, BodyType.Dynamic, body: dynamicBody);

        fixtureSystem.TryCreateFixture(dynamicEnt, new PhysShapeCircle(1f), "fix1", collisionMask: 10);
        physicsSystem.WakeBody(dynamicEnt, body: dynamicBody);

        Assert.That(dynamicBody.Awake);

        physicsSystem.SetAwake((dynamicEnt, dynamicBody), false);
        Assert.That(!dynamicBody.Awake);

        // Clear move buffer
        entManager.System<SharedBroadphaseSystem>().FindNewContacts();

        var staticEnt = entManager.SpawnAtPosition(null, new EntityCoordinates(mapEnt, Vector2.Zero));
        var staticBody = entManager.AddComponent<PhysicsComponent>(staticEnt);
        physicsSystem.SetBodyType(staticEnt, BodyType.Static, body: staticBody);

        fixtureSystem.TryCreateFixture(staticEnt, new PhysShapeCircle(1f), "fix1", collisionLayer: 10);
        physicsSystem.SetCanCollide(staticEnt, true);

        Assert.That(!staticBody.Awake);
        Assert.That(staticBody.ContactCount, Is.EqualTo(0));

        entManager.System<SharedBroadphaseSystem>().FindNewContacts();

        Assert.That(staticBody.ContactCount, Is.EqualTo(1));

        physicsSystem.CollideContacts();

        // Make sure it's actually marked as touching and not just "well it's in range right".
        Assert.That(staticBody.Contacts.First!.Value.IsTouching, Is.EqualTo(true));
    }

    [Test]
    public void SmallIslandsResolveContactsAgainstSharedStaticBody()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var fixtures = entities.System<FixtureSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var (map, _) = sim.CreateMap();

        var wall = entities.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
        var wallBody = entities.AddComponent<PhysicsComponent>(wall);
        var shape = new PolygonShape();
        const int count = 128;
        shape.SetAsBox(0.35f, count + 2f);
        Assert.That(fixtures.TryCreateFixture(wall, shape, "wall", collisionLayer: 1, friction: 0f), Is.True);
        physics.SetCanCollide(wall, true, body: wallBody);

        var bodies = new (EntityUid Uid, PhysicsComponent Body, int Side, float AlongWall)[count];
        for (var i = 0; i < bodies.Length; i++)
        {
            var side = i % 2 == 0 ? 1 : -1;
            var uid = entities.SpawnEntity(null, new EntityCoordinates(map, new Vector2(side * 0.55f, i * 2f - (count - 1f))));
            var body = entities.AddComponent<PhysicsComponent>(uid);
            var alongWall = 0.125f * (i + 1);
            Assert.That(fixtures.TryCreateFixture(uid, new PhysShapeCircle(0.25f), "circle",
                collisionMask: 1, friction: 0f), Is.True);
            physics.SetBodyType(uid, BodyType.Dynamic, body: body);
            physics.SetLinearDamping(uid, body, 0f);
            physics.SetLinearVelocity(uid, new Vector2(-side * 4f, alongWall), body: body);
            bodies[i] = (uid, body, side, alongWall);
        }

        for (var i = 0; i < 4; i++)
            physics.Update(1f / 30);

        foreach (var (uid, body, side, alongWall) in bodies)
        {
            Assert.That(side * body.LinearVelocity.X, Is.GreaterThanOrEqualTo(-0.01f));
            Assert.That(body.LinearVelocity.Y, Is.EqualTo(alongWall).Within(0.001f));
            Assert.That(side * entities.GetComponent<TransformComponent>(uid).LocalPosition.X, Is.GreaterThan(0.5f));
        }
    }

    [Test]
    public void ContactValidationKeepsOrderWhenEndHandlerRemovesAndAddsContacts()
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterEntitySystems(factory => factory.LoadExtraSystemType<ContactOrderRecorder>())
            .InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var fixtures = entities.System<FixtureSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transform = entities.System<SharedTransformSystem>();
        var recorder = entities.System<ContactOrderRecorder>();
        var (map, _) = sim.CreateMap();

        (EntityUid Uid, Fixture Fixture) Spawn(float x, BodyType type)
        {
            var uid = entities.SpawnEntity(null, new EntityCoordinates(map, new Vector2(x, 0f)));
            var body = entities.AddComponent<PhysicsComponent>(uid);
            var fixture = new Fixture(new PhysShapeCircle(0.5f), 1, 1, true);
            fixtures.CreateFixture(uid, "circle", fixture, body: body);
            physics.SetBodyType(uid, type, body: body);
            physics.SetCanCollide(uid, true, body: body);
            if (type == BodyType.Dynamic)
                physics.WakeBody(uid, body: body);
            return (uid, fixture);
        }

        var pairs = new ((EntityUid Uid, Fixture Fixture) Moving, (EntityUid Uid, Fixture Fixture) Static)[5];
        for (var i = 0; i < pairs.Length; i++)
            pairs[i] = (Spawn(4f * i, BodyType.Dynamic), Spawn(4f * i + 0.5f, BodyType.Static));

        void AddContact(int pair)
        {
            var (moving, support) = pairs[pair];
            physics.AddPair("circle", "circle", moving.Fixture.Proxies[0], support.Fixture.Proxies[0]);
        }

        AddContact(0);
        physics.CollideContacts();
        Assert.That(recorder.Events, Is.EqualTo(new[] { (pairs[0].Moving.Uid, true) }));
        recorder.Events.Clear();

        AddContact(1);
        AddContact(2);
        AddContact(3);

        recorder.OnEnd = uid =>
        {
            if (uid != pairs[0].Moving.Uid)
                return;

            var (moving, support) = pairs[2];
            physics.DestroyContact(moving.Fixture.Contacts[support.Fixture]);
            AddContact(4);
        };

        transform.SetLocalPosition(pairs[0].Moving.Uid, new Vector2(-2f, 0f));
        physics.CollideContacts();

        Assert.That(recorder.Events, Is.EqualTo(new[]
        {
            (pairs[0].Moving.Uid, false),
            (pairs[1].Moving.Uid, true),
            (pairs[3].Moving.Uid, true),
            (pairs[4].Moving.Uid, true),
        }));
    }

    [Reflect(false)]
    private sealed class ContactOrderRecorder : EntitySystem
    {
        public readonly List<(EntityUid Entity, bool Started)> Events = new();
        public Action<EntityUid>? OnEnd;

        public override void Initialize()
        {
            SubscribeLocalEvent<PhysicsComponent, StartCollideEvent>(OnStart);
            SubscribeLocalEvent<PhysicsComponent, EndCollideEvent>(OnFinish);
        }

        private void OnStart(Entity<PhysicsComponent> ent, ref StartCollideEvent ev)
        {
            if (ent.Comp.BodyType == BodyType.Dynamic)
                Events.Add((ent.Owner, true));
        }

        private void OnFinish(Entity<PhysicsComponent> ent, ref EndCollideEvent ev)
        {
            if (ent.Comp.BodyType != BodyType.Dynamic)
                return;

            Events.Add((ent.Owner, false));
            OnEnd?.Invoke(ent.Owner);
        }
    }

    /// <summary>
    /// If we reparent a sundries entity to another broadphase does it correctly update.
    /// </summary>
    [Test]
    public void ReparentSundries()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entManager = sim.Resolve<IEntityManager>();
        var mapSys = entManager.System<SharedMapSystem>();
        var xformSys = entManager.System<SharedTransformSystem>();

        var (mapEnt, mapId) = sim.CreateMap();
        var grid = mapSys.CreateGridEntity(mapId);

        mapSys.SetTile(grid, Vector2i.Zero, new Tile(1));
        Assert.That(entManager.HasComponent<BroadphaseComponent>(grid));
        var broadphase = entManager.GetComponent<BroadphaseComponent>(grid);

        var ent = entManager.SpawnEntity(null, new EntityCoordinates(grid, new Vector2(0.5f, 0.5f)));
        var xform = entManager.GetComponent<TransformComponent>(ent);
        Assert.That(broadphase.SundriesTree, Does.Contain(ent));

        var broadphaseData = xform.Broadphase;
        Assert.That(broadphaseData!.Value.Uid, Is.EqualTo(grid.Owner));

        xformSys.SetCoordinates(ent, new EntityCoordinates(mapEnt, Vector2.One));
        Assert.That(broadphase.SundriesTree, Does.Not.Contain(ent));

        Assert.That(entManager.GetComponent<BroadphaseComponent>(mapEnt).SundriesTree, Does.Contain(ent));
        broadphaseData = xform.Broadphase;
        Assert.That(broadphaseData!.Value.Uid, Is.EqualTo(mapEnt));
    }

    /// <summary>
    /// If we reparent a colliding physics entity to another broadphase does it correctly update.
    /// </summary>
    [Test]
    public void ReparentBroadphase()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entManager = sim.Resolve<IEntityManager>();
        var fixturesSystem = entManager.EntitySysManager.GetEntitySystem<FixtureSystem>();
        var physicsSystem = entManager.EntitySysManager.GetEntitySystem<SharedPhysicsSystem>();
        var mapSys = entManager.System<SharedMapSystem>();
        var xformSys = entManager.System<SharedTransformSystem>();

        var (mapEnt, mapId) = sim.CreateMap();
        var grid = mapSys.CreateGridEntity(mapId);
        var gridUid = grid.Owner;

        mapSys.SetTile(grid, Vector2i.Zero, new Tile(1));
        Assert.That(entManager.HasComponent<BroadphaseComponent>(gridUid));
        var broadphase = entManager.GetComponent<BroadphaseComponent>(gridUid);

        var ent = entManager.SpawnEntity(null, new EntityCoordinates(gridUid, new Vector2(0.5f, 0.5f)));
        var physics = entManager.AddComponent<PhysicsComponent>(ent);
        var xform = entManager.GetComponent<TransformComponent>(ent);

        // If we're not collidable we're still on the sundries tree.
        Assert.That(broadphase.StaticSundriesTree, Does.Contain(ent));
        Assert.That(xform.Broadphase!.Value.Uid, Is.EqualTo(gridUid));

        var shape = new PolygonShape();
        shape.SetAsBox(0.5f, 0.5f);
        var fixture = new Fixture(shape, 0, 0, true);
        fixturesSystem.CreateFixture(ent, "fix1", fixture, body: physics, xform: xform);
        physicsSystem.SetCanCollide(ent, true, body: physics);
        Assert.That(physics.CanCollide);

        // Now that we're collidable should be correctly on the grid's tree.
        Assert.That(fixture.ProxyCount, Is.EqualTo(1));
        Assert.That(broadphase.StaticSundriesTree, Does.Not.Contain(ent));

        Assert.That(broadphase.StaticTree.GetProxy(fixture.Proxies[0].ProxyId)!.Equals(fixture.Proxies[0]));

        // Now check we go to the map's tree correctly.
        xformSys.SetCoordinates(ent, new EntityCoordinates(mapEnt, Vector2.One));
        Assert.That(entManager.GetComponent<BroadphaseComponent>(mapEnt).StaticTree.GetProxy(fixture.Proxies[0].ProxyId)!.Equals(fixture.Proxies[0]));
        Assert.That(xform.Broadphase!.Value.Uid.Equals(mapEnt));
    }

    /// <summary>
    /// If we change a grid's map does it still remain not on the general broadphase.
    /// </summary>
    /// <remarks>
    /// Grids are stored on their own broadphase because moving them is costly.
    /// </remarks>
    [Test]
    public void GridMapUpdate()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entManager = sim.Resolve<IEntityManager>();
        var mapSys = entManager.System<SharedMapSystem>();
        var xformSys = entManager.System<SharedTransformSystem>();

        var (map1, mapId1) = sim.CreateMap();
        var (map2, _) = sim.CreateMap();
        var grid = mapSys.CreateGridEntity(mapId1);

        mapSys.SetTile(grid, Vector2i.Zero, new Tile(1));
        var mapBroadphase1 = entManager.GetComponent<BroadphaseComponent>(map1);
        var mapBroadphase2 = entManager.GetComponent<BroadphaseComponent>(map2);
        entManager.TickUpdate(0.016f, false);
#pragma warning disable NUnit2046
        Assert.That(mapBroadphase1.DynamicTree.Count, Is.EqualTo(0));
#pragma warning restore NUnit2046

        xformSys.SetCoordinates(grid, new EntityCoordinates(map1, Vector2.One));
        entManager.TickUpdate(0.016f, false);
#pragma warning disable NUnit2046
        Assert.That(mapBroadphase2.DynamicTree.Count, Is.EqualTo(0));
#pragma warning restore NUnit2046
    }

    [TestCase(false), TestCase(true)]
    public void GridMapTransferKeepsLocalProxiesAccurateAtDistantCoordinates(bool throughNullspace)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var em = sim.Resolve<IEntityManager>();
        var maps = em.System<SharedMapSystem>(); var transforms = em.System<SharedTransformSystem>();
        var physics = em.System<SharedPhysicsSystem>(); var fixtures = em.System<FixtureSystem>();
        var (_, origin) = sim.CreateMap(); var (destination, _) = sim.CreateMap();
        var grid = maps.CreateGridEntity(origin);
        for (var y = 0; y < 4; y++) for (var x = 0; x < 4; x++) maps.SetTile(grid, new Vector2i(x,y), new Tile(1));
        var position = new Vector2(1.12345f, 1.67891f);
        var child = em.SpawnEntity(null, new EntityCoordinates(grid, position));
        var body = em.AddComponent<PhysicsComponent>(child);
        physics.SetBodyType(child, BodyType.Dynamic, body: body);
        fixtures.CreateFixture(child, "probe", new Fixture(new PhysShapeCircle(.1f), 1, 1, false), body: body);
        physics.SetCanCollide(child, true, body: body);
        var fixture = em.GetComponent<FixturesComponent>(child).Fixtures["probe"];
        var originalProxy = fixture.Proxies[0];
        if (throughNullspace)
        {
            transforms.DetachEntity(grid);
            position += new Vector2(.125f, .25f);
            transforms.SetLocalPosition(child, position);
        }
        transforms.SetCoordinates(grid, em.GetComponent<TransformComponent>(grid),
            new EntityCoordinates(destination, new Vector2(8_000_000,-8_000_000)), rotation: new Angle(.83));
        var expected = fixture.Shape.ComputeAABB(new Robust.Shared.Physics.Transform(position, Angle.Zero),0);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Proxies[0], Is.SameAs(originalProxy));
            Assert.That(fixture.Proxies[0].AABB, Is.EqualTo(expected));
            Assert.That(em.GetComponent<TransformComponent>(child).MapUid, Is.EqualTo(destination));
            Assert.That(em.GetComponent<TransformComponent>(child).Broadphase!.Value.Uid, Is.EqualTo(grid.Owner));
            Assert.That(physics.MoveBuffer.Contains(fixture.Proxies[0]), Is.True);
        });
    }

    /// <summary>
    /// If an entity's broadphase is changed are its children's broadphases recursively changed.
    /// </summary>
    [Test]
    public void BroadphaseRecursiveUpdate()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entManager = sim.Resolve<IEntityManager>();
        var system = entManager.EntitySysManager;
        var physicsSystem = system.GetEntitySystem<SharedPhysicsSystem>();
        var lookup = system.GetEntitySystem<EntityLookupSystem>();
        var mapSys = entManager.System<SharedMapSystem>();

        var (map, mapId) = sim.CreateMap();
        var grid = mapSys.CreateGridEntity(mapId);

        mapSys.SetTile(grid, Vector2i.Zero, new Tile(1));
        var gridBroadphase = entManager.GetComponent<BroadphaseComponent>(grid);
        var mapBroadphase = entManager.GetComponent<BroadphaseComponent>(map);

        Assert.That(entManager.EntityQuery<BroadphaseComponent>(true).Count(), Is.EqualTo(2));

        var parent = entManager.SpawnEntity(null, new EntityCoordinates(grid, new Vector2(0.5f, 0.5f)));

        var child1 = entManager.SpawnEntity(null, new EntityCoordinates(parent, Vector2.Zero));
        var child1Xform = entManager.GetComponent<TransformComponent>(child1);

        // Have a non-collidable child and check it doesn't get added too.
        var child2 = entManager.SpawnEntity(null, new EntityCoordinates(child1, Vector2.Zero));
        var child2Xform = entManager.GetComponent<TransformComponent>(child2);
        var child2Body = entManager.AddComponent<PhysicsComponent>(child2);
        physicsSystem.SetCanCollide(child2, false, body: child2Body);
        Assert.That(!child2Body.CanCollide);

        Assert.That(child1Xform.ParentUid, Is.EqualTo(parent));
        Assert.That(child2Xform.ParentUid, Is.EqualTo(child1));

        Assert.That(lookup.FindBroadphase(parent), Is.EqualTo(gridBroadphase));
        Assert.That(lookup.FindBroadphase(child1), Is.EqualTo(gridBroadphase));

        // They should get deparented to the map and updated to the map's broadphase instead.
        mapSys.SetTile(grid, Vector2i.Zero, Tile.Empty);
        Assert.That(lookup.FindBroadphase(parent), Is.EqualTo(mapBroadphase));
        Assert.That(lookup.FindBroadphase(child1), Is.EqualTo(mapBroadphase));
        Assert.That(lookup.FindBroadphase(child2), Is.EqualTo(mapBroadphase));
    }

    [Test]
    public void BroadphaseRecursiveReinsert()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entManager = sim.Resolve<IEntityManager>();
        var system = entManager.EntitySysManager;
        var lookup = system.GetEntitySystem<EntityLookupSystem>();
        var xforms = system.GetEntitySystem<SharedTransformSystem>();
        var physics = system.GetEntitySystem<SharedPhysicsSystem>();
        var fixtures = system.GetEntitySystem<FixtureSystem>();
        var mapSys = entManager.System<SharedMapSystem>();

        var (map, mapId) = sim.CreateMap();
        var grid = mapSys.CreateGridEntity(mapId);
        var gridUid = grid.Owner;
        mapSys.SetTile(grid, Vector2i.Zero, new Tile(1));
        xforms.SetCoordinates(gridUid, new EntityCoordinates(map, new Vector2(10f, 10f)));
        xforms.SetLocalRotation(gridUid, Angle.FromDegrees(90));

        var gridBroadphase = entManager.GetComponent<BroadphaseComponent>(gridUid);
        var broadphaseData = new BroadphaseData(gridUid, false, false);

        var parent = entManager.SpawnEntity(null, new EntityCoordinates(gridUid, new Vector2(0.5f, 0.5f)));
        var child = entManager.SpawnEntity(null, new EntityCoordinates(parent, new Vector2(0.2f, 0f)));
        var collidableChild = entManager.SpawnEntity(null, new EntityCoordinates(child, new Vector2(0.1f, 0f)));
        var parentXform = entManager.GetComponent<TransformComponent>(parent);
        var childXform = entManager.GetComponent<TransformComponent>(child);
        var collidableXform = entManager.GetComponent<TransformComponent>(collidableChild);
        var collidableBody = entManager.AddComponent<PhysicsComponent>(collidableChild);

        var shape = new PolygonShape();
        shape.SetAsBox(0.25f, 0.25f);
        fixtures.CreateFixture(
            collidableChild,
            "fix1",
            new Fixture(shape, 0, 0, false),
            body: collidableBody,
            xform: collidableXform);
        physics.SetCanCollide(collidableChild, true, body: collidableBody);
        lookup.FindAndAddToEntityTree(collidableChild, false, collidableXform);

        Assert.That(parentXform.Broadphase, Is.EqualTo(broadphaseData));
        Assert.That(childXform.Broadphase, Is.EqualTo(broadphaseData));
        Assert.That(collidableXform.Broadphase, Is.EqualTo(new BroadphaseData(gridUid, true, true)));
        Assert.That(gridBroadphase.SundriesTree, Does.Contain(parent));
        Assert.That(gridBroadphase.SundriesTree, Does.Contain(child));
        Assert.That(gridBroadphase.StaticTree.Count, Is.EqualTo(1));

        lookup.RemoveFromEntityTree(parent, parentXform);
        Assert.That(parentXform.Broadphase, Is.Null);
        Assert.That(childXform.Broadphase, Is.Null);
        Assert.That(collidableXform.Broadphase, Is.Null);
        Assert.That(gridBroadphase.SundriesTree, Does.Not.Contain(parent));
        Assert.That(gridBroadphase.SundriesTree, Does.Not.Contain(child));
        Assert.That(gridBroadphase.StaticTree.Count, Is.EqualTo(0));

        lookup.FindAndAddToEntityTree(parent, true, parentXform);

        Assert.That(parentXform.Broadphase, Is.EqualTo(broadphaseData));
        Assert.That(childXform.Broadphase, Is.EqualTo(broadphaseData));
        Assert.That(collidableXform.Broadphase, Is.EqualTo(new BroadphaseData(gridUid, true, true)));
        Assert.That(gridBroadphase.SundriesTree, Does.Contain(parent));
        Assert.That(gridBroadphase.SundriesTree, Does.Contain(child));
        Assert.That(gridBroadphase.StaticTree.Count, Is.EqualTo(1));

        var parentWorld = xforms.GetWorldPosition(parent);
        var childWorld = xforms.GetWorldPosition(child);
        var collidableWorld = xforms.GetWorldPosition(collidableChild);

        var found = lookup.GetEntitiesIntersecting(mapId, Box2.CenteredAround(parentWorld, Vector2.One));
        Assert.That(found, Does.Contain(parent));

        found = lookup.GetEntitiesIntersecting(mapId, Box2.CenteredAround(childWorld, Vector2.One));
        Assert.That(found, Does.Contain(child));

        found = lookup.GetEntitiesIntersecting(mapId, Box2.CenteredAround(collidableWorld, Vector2.One));
        Assert.That(found, Does.Contain(collidableChild));
    }

    /// <summary>
    /// Check that broadphases properly recursively update when entities move between maps and grids. The broadphase
    /// updating handles grids separately from other entities, this is intended to be an exhaustive check that the
    /// broadphase always gets updated. E.g., this previously failed when a grid moved from one map to another
    /// </summary>
    [Test]
    public void EntMapChangeRecursiveUpdate()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entManager = sim.Resolve<IEntityManager>();
        var system = entManager.EntitySysManager;
        var lookup = system.GetEntitySystem<EntityLookupSystem>();
        var xforms = system.GetEntitySystem<SharedTransformSystem>();
        var physSystem = system.GetEntitySystem<SharedPhysicsSystem>();
        var fixtures = system.GetEntitySystem<FixtureSystem>();
        var mapSys = entManager.System<SharedMapSystem>();

        // setup maps
        var (mapA, mapAId) = sim.CreateMap();
        var (mapB, mapBId) = sim.CreateMap();

        // setup grids
        var gridAComp = mapSys.CreateGridEntity(mapAId);
        var gridBComp = mapSys.CreateGridEntity(mapBId);
        var gridCComp = mapSys.CreateGridEntity(mapAId);
        var gridA = gridAComp.Owner;
        var gridB = gridBComp.Owner;
        var gridC = gridCComp.Owner;
        xforms.SetLocalPosition(gridC, new Vector2(10, 10));
        mapSys.SetTile(gridAComp, Vector2i.Zero, new Tile(1));
        mapSys.SetTile(gridBComp, Vector2i.Zero, new Tile(1));
        mapSys.SetTile(gridCComp, Vector2i.Zero, new Tile(1));

        // set up test entities
        var parent = entManager.SpawnEntity(null, new EntityCoordinates(mapA, new Vector2(200,200)));
        var parentXform = entManager.GetComponent<TransformComponent>(parent);
        var child = entManager.SpawnEntity(null, new EntityCoordinates(parent, Vector2.Zero));
        var childXform = entManager.GetComponent<TransformComponent>(child);
        var childBody = entManager.AddComponent<PhysicsComponent>(child);
        var childFixtures = entManager.GetComponent<FixturesComponent>(child);

        // enable collision for the child
        var shape = new PolygonShape();
        shape.SetAsBox(0.5f, 0.5f);
        fixtures.CreateFixture(child, "fix1", new Fixture(shape, 0, 0, false), body: childBody, xform: childXform);
        physSystem.SetCanCollide(child, true, body: childBody);
        Assert.That(childBody.CanCollide);

        // Initially on mapA
        var AssertMap = (EntityUid map, EntityUid otherMap, Vector2 pos) =>
        {
            var broadphase = entManager.GetComponent<BroadphaseComponent>(map);
            Assert.That(parentXform.ParentUid == map);
            Assert.That(parentXform.MapUid == map);
            Assert.That(childXform.MapUid == map);
            Assert.That(lookup.FindBroadphase(parent), Is.EqualTo(broadphase));
            Assert.That(lookup.FindBroadphase(child), Is.EqualTo(broadphase));
            Assert.That(parentXform.Broadphase == new BroadphaseData(map, false, false));
            Assert.That(childXform.Broadphase == new BroadphaseData(map, true, true));
        };
        AssertMap(mapA, mapB, new Vector2(200, 200));

        // we are now going to test several broadphase updates where we relocate the parent entity such that it moves:
        // - map to map with a map change
        // - map to grid with a map change
        // - grid to grid with a map change
        // - grid to map with a map change
        // - map to grid without a map change
        // - grid to grid without a map change
        // - grid to map without a map change

        // Move to map B (map to map with a map change)
        xforms.SetCoordinates(parent, new EntityCoordinates(mapB, new Vector2(100, 100)));
        AssertMap(mapB, mapA, new Vector2(100, 100));

        // Move to gridA on mapA (map to grid with a map change)
        xforms.SetCoordinates(parent, new EntityCoordinates(gridA, default));
        var AssertGrid = (EntityUid grid, EntityUid map, EntityUid otherMap, Vector2 pos) =>
        {
            var broadphase = entManager.GetComponent<BroadphaseComponent>(grid);
            var gridXform = entManager.GetComponent<TransformComponent>(grid);
            Assert.That(gridXform.ParentUid == map);
            Assert.That(gridXform.MapUid == map);
            Assert.That(parentXform.ParentUid == grid);
            Assert.That(parentXform.MapUid == map);
            Assert.That(childXform.MapUid == map);
            Assert.That(lookup.FindBroadphase(parent), Is.EqualTo(broadphase));
            Assert.That(lookup.FindBroadphase(child), Is.EqualTo(broadphase));
            Assert.That(parentXform.Broadphase == new BroadphaseData(grid, false, false));
            Assert.That(childXform.Broadphase == new BroadphaseData(grid, true, true));
        };
        AssertGrid(gridA, mapA, mapB, Vector2.Zero);

        // Move to gridB on mapB (grid to grid with a map change)
        xforms.SetCoordinates(parent, new EntityCoordinates(gridB, default));
        AssertGrid(gridB, mapB, mapA, Vector2.Zero);

        // move to mapA (grid to map with a map change)
        xforms.SetCoordinates(parent, new EntityCoordinates(mapA, new Vector2(200, 200)));
        AssertMap(mapA, mapB, new Vector2(200, 200));

        // move to gridA on mapA (map to grid without a map change)
        xforms.SetCoordinates(parent, new EntityCoordinates(gridA, default));
        AssertGrid(gridA, mapA, mapB, Vector2.Zero);

        // move to gridC on mapA (grid to grid without a map change)
        xforms.SetCoordinates(parent, new EntityCoordinates(gridC, default));
        AssertGrid(gridC, mapA, mapB, new Vector2(10, 10));

        // move to gridC on mapA (grid to map without a map change)
        xforms.SetCoordinates(parent, new EntityCoordinates(mapA, new Vector2(50, 50)));
        AssertMap(mapA, mapB, new Vector2(50, 50));

        // Finally, we check if the broadphase updates if the whole grid moves, instead of just the entity
        // first, move it to a grid:
        xforms.SetCoordinates(parent, new EntityCoordinates(gridC, default));
        AssertGrid(gridC, mapA, mapB, new Vector2(10, 10));

        // then move the grid to a new map:
        xforms.SetCoordinates(gridC, new EntityCoordinates(mapB, new Vector2(200,200)));
        // Asserting child pos NOT gridC pos.
        AssertGrid(gridC, mapB, mapA, new Vector2(10, 10));
    }

    /// <summary>
    /// If an entity's broadphase is changed to nullspace are its children updated.
    /// </summary>
    [Test]
    public void BroadphaseRecursiveNullspaceUpdate()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entManager = sim.Resolve<IEntityManager>();
        var system = entManager.EntitySysManager;
        var xformSystem = system.GetEntitySystem<SharedTransformSystem>();
        var physSystem = system.GetEntitySystem<SharedPhysicsSystem>();
        var lookup = system.GetEntitySystem<EntityLookupSystem>();
        var fixtures = system.GetEntitySystem<FixtureSystem>();
        var (mapUid, mapId) = sim.CreateMap();

        var mapBroadphase = entManager.GetComponent<BroadphaseComponent>(mapUid);

        Assert.That(entManager.EntityQuery<BroadphaseComponent>(true).Count(), Is.EqualTo(1));

        var parent = entManager.SpawnEntity(null, new MapCoordinates(Vector2.Zero, mapId));
        var parentXform = entManager.GetComponent<TransformComponent>(parent);
        entManager.AddComponent<PhysicsComponent>(parent);

        var child1 = entManager.SpawnEntity(null, new EntityCoordinates(parent, Vector2.Zero));
        var child1Xform = entManager.GetComponent<TransformComponent>(child1);
        var child1Body = entManager.AddComponent<PhysicsComponent>(child1);

        var shape = new PolygonShape();
        shape.SetAsBox(0.5f, 0.5f);
        fixtures.CreateFixture(child1, "fix1", new Fixture(shape, 0, 0, false), body: child1Body, xform: child1Xform);
        physSystem.SetCanCollide(child1, true, body: child1Body);
        Assert.That(child1Body.CanCollide);

        // Have a non-collidable child and check it doesn't get added too.
        var child2 = entManager.SpawnEntity(null, new EntityCoordinates(child1, Vector2.Zero));
        var child2Xform = entManager.GetComponent<TransformComponent>(child2);
        var child2Body = entManager.AddComponent<PhysicsComponent>(child2);
        physSystem.SetCanCollide(child2, false, body: child2Body);
        Assert.That(!child2Body.CanCollide);

        Assert.That(child1Xform.ParentUid, Is.EqualTo(parent));
        Assert.That(child2Xform.ParentUid, Is.EqualTo(child1));

        Assert.That(lookup.FindBroadphase(parent), Is.EqualTo(mapBroadphase));
        Assert.That(lookup.FindBroadphase(child1), Is.EqualTo(mapBroadphase));
        Assert.That(lookup.FindBroadphase(child2), Is.EqualTo(mapBroadphase));

        // They should get deparented to the map and updated to the map's broadphase instead.
        xformSystem.DetachEntity(parent, parentXform);
        Assert.That(lookup.FindBroadphase(parent), Is.EqualTo(null));
        Assert.That(lookup.FindBroadphase(child1), Is.EqualTo(null));
        Assert.That(lookup.FindBroadphase(child2), Is.EqualTo(null));

        // Can't assert CanCollide because they may still want to be valid when coming out of nullspace.

        // Check it goes back to normal
        xformSystem.SetParent(parent, parentXform, mapUid);
        Assert.That(lookup.FindBroadphase(parent), Is.EqualTo(mapBroadphase));
        Assert.That(lookup.FindBroadphase(child1), Is.EqualTo(mapBroadphase));
        Assert.That(lookup.FindBroadphase(child2), Is.EqualTo(mapBroadphase));
    }
}
