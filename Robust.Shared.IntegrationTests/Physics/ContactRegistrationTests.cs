using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Events;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Reflection;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class ContactRegistrationTests : RobustIntegrationTest
{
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
            await instance.WaitPost(() => Exercise(instance.EntMan, multipleChildren, hard));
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
        public override void Initialize() => SubscribeLocalEvent<PhysicsComponent, PreventCollideEvent>(Filter);
        private void Filter(EntityUid uid, PhysicsComponent body, ref PreventCollideEvent args)
        {
            var callback = OnFilter;
            OnFilter = null;
            callback?.Invoke();
        }
    }
}
