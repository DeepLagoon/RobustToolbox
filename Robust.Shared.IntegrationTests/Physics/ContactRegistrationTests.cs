using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Reflection;
using Robust.Shared.Threading;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class ContactRegistrationTests : RobustIntegrationTest
{
    // The static target adds one moved proxy but no additional contact.
    [TestCase(254, false, false)]
    [TestCase(255, false, false)]
    [TestCase(256, true, false)]
    [TestCase(257, true, true)]
    public void ContactDispatchKeepsSerialOrder(int count, bool dispatchPairs, bool dispatchManifolds)
    {
        var serial = Collect(false);
        Assert.That(serial, Has.Length.EqualTo(count));
        Assert.That(Collect(true), Is.EqualTo(serial));

        EntityUid[] Collect(bool reverse)
        {
            var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
            var entities = sim.Resolve<IEntityManager>();
            var broadphase = entities.System<SharedBroadphaseSystem>();
            var map = sim.CreateMap();
            // Create the static body last, so every smaller proxy finds its
            // own pair with the target. Include a final partial worker batch.
            for (var i = 0; i < count; i++)
                Spawn(entities, map.Uid, new PhysShapeCircle(.2f), BodyType.Dynamic, new Vector2(i - count / 2, 0), true);
            var target = Spawn(entities, map.Uid, new PhysShapeCircle(130), BodyType.Static, Vector2.Zero, true);
            var physics = entities.System<SharedPhysicsSystem>();
            Mock<IParallelManager>? scheduler = null;
            if (reverse)
            {
                scheduler = new Mock<IParallelManager>(MockBehavior.Strict);
                scheduler.Setup(p => p.ProcessNow(It.IsAny<IParallelRobustJob>(), It.IsAny<int>()))
                    .Callback<IParallelRobustJob, int>((job, batches) =>
                    {
                        Assert.That(batches, Is.GreaterThan(1));
                        for (var i = batches - 1; i >= 0; i--)
                            job.Execute(i);
                    });
                typeof(SharedBroadphaseSystem).GetField("_parallel", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(broadphase, scheduler.Object);
                scheduler.Setup(p => p.ProcessNow(It.IsAny<IParallelBulkRobustJob>(), count))
                    .Callback<IParallelBulkRobustJob, int>((job, amount) => job.ExecuteRange(0, amount));
                typeof(SharedPhysicsSystem).GetField("_parallel", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(physics, scheduler.Object);
            }

            broadphase.FindNewContacts();
            physics.CollideContacts();
            if (scheduler != null)
            {
                scheduler.Verify(p => p.ProcessNow(It.IsAny<IParallelRobustJob>(), It.IsAny<int>()),
                    dispatchPairs ? Times.Once() : Times.Never());
                scheduler.Verify(p => p.ProcessNow(It.IsAny<IParallelBulkRobustJob>(), count),
                    dispatchManifolds ? Times.Once() : Times.Never());
            }

            Assert.That(target.Body.Contacts.All(c => c.IsTouching), Is.True);
            return target.Body.Contacts.Select(c => c.OtherEnt(target.Uid)).ToArray();
        }
    }

    [TestCase(80, false)]
    [TestCase(80, true)]
    [TestCase(4, false)]
    public void LocalSubstepsKeepContactOrderAndIncludeAppendsDuringFiltering(int outside, bool append)
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterEntitySystems(factory => factory.LoadExtraSystemType<ContactFilterCallback>())
            .InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var cfg = sim.Resolve<IConfigurationManager>();
        cfg.SetCVar(CVars.NetTickrate, 30);
        cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        cfg.SetCVar(CVars.LocalGridSubsteps, true);
        var map = sim.CreateMap();
        var maps = entities.System<SharedMapSystem>();
        var physics = entities.System<SharedPhysicsSystem>();
        var callback = entities.System<ContactFilterCallback>();
        var ship = maps.CreateGridEntity(map.MapId);
        var other = maps.CreateGridEntity(map.MapId);
        for (var x = 0; x < 8; x++)
            maps.SetTile(ship, new Vector2i(x, 0), new Tile(1));
        maps.SetTile(other, Vector2i.Zero, new Tile(1));
        entities.System<SharedTransformSystem>().SetLocalPosition(other, new Vector2(-1.35f, 0));
        physics.SetBodyType(ship, BodyType.Dynamic);
        physics.SetLinearVelocity(ship, new Vector2(0, 24));

        // Vary the size of the outside pass to exercise both sparse and full traversal.
        for (var i = 0; i < outside; i++)
        {
            var pos = new Vector2(100 + 3 * i, 0);
            Spawn(entities, map.Uid, new PhysShapeCircle(.2f), BodyType.Dynamic, pos);
            Spawn(entities, map.Uid, new PhysShapeCircle(.2f), BodyType.Static, pos);
        }

        var cargo = new[] { 1, 3, 5 }.Select(x =>
            Spawn(entities, ship.Owner, new PhysShapeCircle(.2f), BodyType.Dynamic, new Vector2(x, .5f))).ToArray();
        var expected = new List<EntityUid>();
        // Register in an order different from both forward and reverse hierarchy traversal.
        foreach (var i in new[] { 1, 2, 0 })
        {
            var anchor = Spawn(entities, ship.Owner, new PhysShapeCircle(.2f), BodyType.Static, new Vector2(1 + i * 2, .5f));
            physics.AddPair("body", "body", cargo[i].Fixture.Proxies[0], anchor.Fixture.Proxies[0]);
            expected.Add(cargo[i].Uid);
        }

        var scopeSize = 0;
        var firstPass = false;
        var visited = 0;
        physics.DetailedDiagnostics = true;
        physics.DiagnosticTiming = (name, _, count) =>
        {
            if (name == "counter.contacts.filter.visited" && !firstPass)
                visited = count;
            else if (name == "physics.local_build_scope")
            {
                scopeSize = count;
                if (!append)
                    return;

                cargo[1].Body.Contacts.Single().Flags |= ContactFlags.Filter;
                callback.OnFilter = () =>
                {
                    var late = Spawn(entities, ship.Owner, new PhysShapeCircle(.2f), BodyType.Static, new Vector2(1, .5f));
                    physics.AddPair("body", "body", cargo[0].Fixture.Proxies[0], late.Fixture.Proxies[0]);
                };
            }
            else if (name == "physics.collide" && !firstPass)
            {
                firstPass = true;
                if (append)
                    expected.Add(cargo[0].Uid);
                Assert.That(callback.Started, Is.EqualTo(expected));
            }
        };
        try
        {
            physics.Update(1f / 30);
        }
        finally
        {
            physics.DiagnosticTiming = null;
            physics.DetailedDiagnostics = false;
        }

        // The stationary obstacle stays outside. The moving ship carries all six children.
        Assert.That(scopeSize, Is.EqualTo(7));
        Assert.That(firstPass, Is.True);
        Assert.That(callback.Started.Count, Is.EqualTo(outside + expected.Count));
        if (!append)
            Assert.That(visited, Is.EqualTo(outside == 80 ? 3 : 7));
    }

    [Test]
    public void OutsidePassDiscardsPreparedOverlapsAfterFilterCallback()
    {
        IDependencyCollection? dependencies = null;
        var sim = RobustServerSimulation.NewSimulation().RegisterDependencies(c =>
        {
            dependencies = c;
            c.Register<IParallelManager, ParallelManager>(overwrite: true);
            c.Register<IParallelManagerInternal, ParallelManager>(overwrite: true);
        }).RegisterEntitySystems(factory => factory.LoadExtraSystemType<ContactFilterCallback>())
          .ChangeCVar(cfg =>
          {
              dependencies!.Resolve<IParallelManagerInternal>().Initialize();
              cfg.SetCVar(CVars.ThreadParallelCount, 8);
          }).InitializeInstance();

        // Replicated settings need the simulation's server network manager initialized.
        var config = sim.Resolve<IConfigurationManager>();
        config.SetCVar(CVars.NetTickrate, 30);
        config.SetCVar(CVars.TargetMinimumTickrate, 30);
        config.SetCVar(CVars.LocalGridSubsteps, true);
        var entities = sim.Resolve<IEntityManager>();
        var physics = entities.System<SharedPhysicsSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var maps = entities.System<SharedMapSystem>();
        var map = sim.CreateMap();
        var ship = maps.CreateGridEntity(map.MapId);
        var wall = maps.CreateGridEntity(map.MapId);
        maps.SetTile(ship, Vector2i.Zero, new Tile(1));
        maps.SetTile(wall, Vector2i.Zero, new Tile(1));
        transforms.SetLocalPosition(wall, new Vector2(-1.35f, 0));
        physics.SetBodyType(ship, BodyType.Dynamic);
        physics.SetLinearVelocity(ship, new Vector2(0, 24));

        var order = new List<EntityUid>();
        var pairs = new List<Contact>();
        for (var i = 0; i < 1600; i++)
        {
            var pos = new Vector2(100 + i * 3, 0);
            var moving = Spawn(entities, map.Uid, new PhysShapeCircle(.2f), BodyType.Dynamic, pos);
            var target = Spawn(entities, map.Uid, new PhysShapeCircle(.2f), BodyType.Static, pos);
            physics.AddPair("body", "body", moving.Fixture.Proxies[0], target.Fixture.Proxies[0]);
            pairs.Add(moving.Body.Contacts.Single());
            order.Add(moving.Uid);
        }

        var callback = entities.System<ContactFilterCallback>();
        var thread = Environment.CurrentManagedThreadId;
        var ran = false;
        var classified = 0;
        physics.DiagnosticTiming = (name, _, items) =>
        {
            if (name == "counter.physics.contacts.parallel_candidates")
                classified += (int)items;

            if (name != "physics.local_build_scope")
                return;

            pairs[10].Flags |= ContactFlags.Filter;
            callback.OnFilter = () =>
            {
                ran = true;
                Assert.That(Environment.CurrentManagedThreadId, Is.EqualTo(thread));
                // This was an overlapping pair at the time of the parallel pass.
                transforms.SetLocalPosition(order[^1], new Vector2(100, 100));
            };
        };

        physics.Update(1f / 30);
        Assert.That(classified, Is.GreaterThanOrEqualTo(1600));
        Assert.That(ran, Is.True);
        Assert.That(entities.GetComponent<PhysicsComponent>(order[^1]).ContactCount, Is.Zero);
        Assert.That(callback.Started, Is.EqualTo(order.Take(order.Count - 1)));
    }

    [Test]
    public void FilterCallbackCanGrowTheContactPassBeyondItsInitialBuffer()
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterEntitySystems(factory => factory.LoadExtraSystemType<ContactFilterCallback>())
            .InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var map = sim.CreateMap();
        var physics = entities.System<SharedPhysicsSystem>();
        var a = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Static, Vector2.Zero);
        for (var i = 0; i < 2; i++)
        {
            var b = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Dynamic, new Vector2(.25f, 0));
            physics.AddPair("body", "body", a.Fixture.Proxies[0], b.Fixture.Proxies[0]);
        }
        a.Body.Contacts.First!.Value.Flags |= ContactFlags.Filter;
        entities.System<ContactFilterCallback>().OnFilter = () =>
        {
            for (var i = 0; i < 96; i++)
            {
                var b = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Dynamic, new Vector2(.25f, 0));
                physics.AddPair("body", "body", a.Fixture.Proxies[0], b.Fixture.Proxies[0]);
            }
        };

        Assert.DoesNotThrow(() => physics.CollideContacts());
        Assert.That(a.Fixture.Contacts, Has.Count.EqualTo(98));
        Assert.That(a.Body.Contacts, Has.Count.EqualTo(98));
        foreach (var contact in a.Body.Contacts)
        {
            Assert.That(contact.Enabled, Is.True);
            Assert.That(contact.MapNode.List, Is.Not.Null);
            Assert.That(contact.BodyANode.List, Is.SameAs(contact.BodyA!.Contacts));
            Assert.That(contact.BodyBNode.List, Is.SameAs(contact.BodyB!.Contacts));
        }
        Assert.DoesNotThrow(() => physics.CollideContacts());
        Assert.That(a.Body.Contacts, Has.Count.EqualTo(98));
    }

    [Test]
    public void AThrowingFilterDoesNotBreakTheNextContactPass()
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterEntitySystems(factory => factory.LoadExtraSystemType<ContactFilterCallback>())
            .InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var map = sim.CreateMap();
        var physics = entities.System<SharedPhysicsSystem>();
        var a = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Static, Vector2.Zero);
        var b = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Dynamic, new Vector2(.25f, 0));
        physics.AddPair("body", "body", a.Fixture.Proxies[0], b.Fixture.Proxies[0]);
        a.Body.Contacts.First!.Value.Flags |= ContactFlags.Filter;
        entities.System<ContactFilterCallback>().OnFilter = () => throw new InvalidOperationException("test filter failure");
        Assert.Throws<InvalidOperationException>(() => physics.CollideContacts());
        AssertComplete(a, b);
        Assert.DoesNotThrow(() => physics.CollideContacts());
        AssertComplete(a, b);
        physics.DestroyContact(a.Body.Contacts.First!.Value);
        AssertEmpty(a, b);
    }

    [Test, Combinatorial]
    public async Task RepeatedPairsLeaveOneCompleteContact(
        [Values] bool client, [Values] bool multipleChildren, [Values] bool hard)
    {
        if (client)
        {
            var server = StartServer(new ServerIntegrationOptions { Pool = false, LoadTestAssembly = false });
            var instance = StartClient(new ClientIntegrationOptions { Pool = false, LoadTestAssembly = false });
            await Task.WhenAll(server.WaitIdleAsync(), instance.WaitIdleAsync());
            instance.SetConnectTarget(server);
            await instance.WaitPost(() => instance.ResolveDependency<IClientNetManager>().ClientConnect(null!, 0, null!));
            for (var i = 0; i < 10; i++)
            {
                await server.WaitRunTicks(1);
                await instance.WaitRunTicks(1);
            }
            await instance.WaitAssertion(() =>
            {
                Assert.That(instance.EntMan.System<SharedPhysicsSystem>().ShouldProcessContactsInline(1), Is.False);
                Exercise(instance.EntMan, multipleChildren, hard);
            });
        }
        else
        {
            var instance = StartServer(new ServerIntegrationOptions { Pool = false, LoadTestAssembly = false });
            await instance.WaitIdleAsync();
            await instance.WaitPost(() => Exercise(instance.EntMan, multipleChildren, hard));
        }
    }

    private static void Exercise(IEntityManager entities, bool multipleChildren, bool hard)
    {
        var map = entities.System<SharedMapSystem>().CreateMap(out _);
        var physics = entities.System<SharedPhysicsSystem>();
        var broadphase = entities.System<SharedBroadphaseSystem>();
        IPhysShape shape = new PhysShapeCircle(.5f);
        if (multipleChildren)
        {
            var chain = new ChainShape();
            chain.CreateLoop(new[] { new Vector2(-1, -1), new Vector2(1, -1), new Vector2(1, 1), new Vector2(-1, 1) });
            shape = chain;
        }

        var a = Spawn(entities, map, shape, BodyType.Static, Vector2.Zero, hard);
        var b = Spawn(entities, map, new PhysShapeCircle(.5f), BodyType.Dynamic,
            multipleChildren ? Vector2.One : new Vector2(.5f, 0), hard);

        // A chain contributes several child proxies to the same buffered fixture pair.
        broadphase.FindNewContacts();
        AssertComplete(a, b);
        var contact = a.Fixture.Contacts[b.Fixture];
        for (var i = 0; i < 16; i++)
        {
            physics.AddPair("body", "body", a.Fixture.Proxies[0], b.Fixture.Proxies[0]);
            physics.AddPair("body", "body", b.Fixture.Proxies[0], a.Fixture.Proxies[0]);
            AssertComplete(a, b);
            Assert.That(a.Fixture.Contacts[b.Fixture], Is.SameAs(contact));
        }

        physics.DestroyContact(contact);
        AssertEmpty(a, b);
        // Reusing the pooled contact must not inherit any dangling list nodes.
        physics.AddPair("body", "body", a.Fixture.Proxies[0], b.Fixture.Proxies[0]);
        AssertComplete(a, b);
        entities.DeleteEntity(b.Uid);
        Assert.That(a.Fixture.Contacts, Is.Empty);
        Assert.That(a.Body.Contacts, Is.Empty);
        physics.CollideContacts();
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    public void FilterCallbackMayInvalidateThePendingPair(int operation)
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterEntitySystems(factory => factory.LoadExtraSystemType<ContactFilterCallback>())
            .InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var map = sim.CreateMap();
        var a = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Static, Vector2.Zero);
        var b = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Dynamic, new Vector2(.5f, 0));
        var physics = entities.System<SharedPhysicsSystem>();
        var callback = entities.System<ContactFilterCallback>();
        callback.OnFilter = () =>
        {
            switch (operation)
            {
                case 0:
                    physics.AddPair("body", "body", b.Fixture.Proxies[0], a.Fixture.Proxies[0]);
                    break;
                case 1:
                    entities.System<FixtureSystem>().DestroyFixture(b.Uid, "body");
                    break;
                case 2:
                    var destination = entities.System<SharedMapSystem>().CreateMap(out _);
                    entities.System<SharedTransformSystem>().SetCoordinates(b.Uid,
                        new EntityCoordinates(destination, Vector2.Zero));
                    break;
                case 3:
                    var fixtures = entities.System<FixtureSystem>();
                    fixtures.DestroyFixture(b.Uid, "body");
                    fixtures.CreateFixture(b.Uid, "body", new Fixture(new PhysShapeCircle(.5f), 1, 1, false));
                    break;
                case 4:
                    // The fixture and shape still exist, but this broadphase pair is stale.
                    entities.System<EntityLookupSystem>().ReleaseProxies(b.Fixture);
                    break;
            }
        };

        physics.AddPair("body", "body", a.Fixture.Proxies[0], b.Fixture.Proxies[0]);
        Assert.That(callback.OnFilter, Is.Null);
        if (operation != 0)
            AssertEmpty(a, b);
        else
        {
            AssertComplete(a, b);
            physics.DestroyContact(a.Fixture.Contacts[b.Fixture]);
            AssertEmpty(a, b);
        }
        physics.CollideContacts();
    }

    [Test]
    public void ReleasedProxiesInvalidateExistingAndPendingContacts()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var map = sim.CreateMap();
        var a = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Static, Vector2.Zero);
        var b = Spawn(entities, map.Uid, new PhysShapeCircle(.5f), BodyType.Dynamic, new Vector2(.5f, 0));
        var physics = entities.System<SharedPhysicsSystem>();
        var stale = b.Fixture.Proxies[0];
        physics.AddPair("body", "body", a.Fixture.Proxies[0], stale);
        AssertComplete(a, b);
        entities.System<EntityLookupSystem>().ReleaseProxies(b.Fixture);
        physics.CollideContacts();
        AssertEmpty(a, b);
        physics.AddPair("body", "body", a.Fixture.Proxies[0], stale);
        AssertEmpty(a, b);
    }

    private static (EntityUid Uid, PhysicsComponent Body, Fixture Fixture) Spawn(
        IEntityManager entities, EntityUid parent, IPhysShape shape, BodyType type, Vector2 position, bool hard = false)
    {
        var uid = entities.SpawnEntity(null, new EntityCoordinates(parent, position));
        var physics = entities.System<SharedPhysicsSystem>();
        var body = entities.AddComponent<PhysicsComponent>(uid);
        physics.SetBodyType(uid, type, body: body);
        var fixture = new Fixture(shape, 1, 1, hard);
        entities.System<FixtureSystem>().CreateFixture(uid, "body", fixture, body: body);
        physics.SetCanCollide(uid, true, body: body);
        if (type == BodyType.Dynamic)
            physics.WakeBody(uid, body: body);
        return (uid, body, fixture);
    }

    private static void AssertComplete((EntityUid Uid, PhysicsComponent Body, Fixture Fixture) a,
        (EntityUid Uid, PhysicsComponent Body, Fixture Fixture) b)
    {
        Assert.That(a.Fixture.Contacts.Count, Is.EqualTo(1));
        Assert.That(b.Fixture.Contacts.Count, Is.EqualTo(1));
        var contact = a.Fixture.Contacts[b.Fixture];
        Assert.That(b.Fixture.Contacts[a.Fixture], Is.SameAs(contact));
        Assert.That(a.Body.Contacts.Single(), Is.SameAs(contact));
        Assert.That(b.Body.Contacts.Single(), Is.SameAs(contact));
        Assert.That(contact.MapNode.List, Is.Not.Null);
        Assert.That(contact.MapNode.List!.Count, Is.EqualTo(1));
        Assert.That(contact.BodyANode.List, Is.SameAs(contact.BodyA!.Contacts));
        Assert.That(contact.BodyBNode.List, Is.SameAs(contact.BodyB!.Contacts));
    }

    private static void AssertEmpty((EntityUid Uid, PhysicsComponent Body, Fixture Fixture) a,
        (EntityUid Uid, PhysicsComponent Body, Fixture Fixture) b)
    {
        Assert.That(a.Fixture.Contacts, Is.Empty);
        Assert.That(b.Fixture.Contacts, Is.Empty);
        Assert.That(a.Body.Contacts, Is.Empty);
        Assert.That(b.Body.Contacts, Is.Empty);
    }

    [Reflect(false)]
    public sealed class ContactFilterCallback : EntitySystem
    {
        public Action? OnFilter;
        public readonly List<EntityUid> Started = new();

        public override void Initialize()
        {
            SubscribeLocalEvent<PhysicsComponent, PreventCollideEvent>(Filter);
            SubscribeLocalEvent<PhysicsComponent, StartCollideEvent>(OnStart);
        }

        private void OnStart(EntityUid uid, PhysicsComponent body, ref StartCollideEvent args)
        {
            if (body.BodyType == BodyType.Dynamic)
                Started.Add(uid);
        }

        private void Filter(EntityUid uid, PhysicsComponent body, ref PreventCollideEvent args)
        {
            var callback = OnFilter;
            OnFilter = null;
            callback?.Invoke();
        }
    }
}
