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
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Systems;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Physics;

[TestFixture]
public sealed class StaticGridContactSleepTests
{
    [TestCase(false), TestCase(true)]
    public void DormantContactsKeepTheirBodyAndFixtureLinksAcrossIdlePasses(bool terrainMap)
    {
        var scene = new Scene(terrainMap);
        scene.Sleep();
        var contact = scene.Contact;
        for (var i = 0; i < 32; i++)
            scene.Physics.CollideContacts();
        Assert.That(scene.Physics.ActiveContactCount, Is.Zero);
        Assert.That(scene.Physics.DormantGridContactCount, Is.EqualTo(1));
        Assert.That(scene.A.Body.Contacts.First!.Value, Is.SameAs(contact));
        Assert.That(scene.B.Body.Contacts.First!.Value, Is.SameAs(contact));
        Assert.That(scene.A.Fixture.Contacts[scene.B.Fixture], Is.SameAs(contact));
        Assert.That(contact.IsTouching, Is.True);
        Assert.That(contact.MapNode.List, Is.Not.Null);
    }

    [Test]
    public void AnEmptyJointComponentDoesNotKeepRestingCargoActive()
    {
        var scene = new Scene();
        scene.Entities.AddComponent<JointComponent>(scene.A.Uid);
        scene.Sleep();
        Assert.That(scene.Physics.ActiveContactCount, Is.Zero);
    }

    [TestCase("impulse"), TestCase("force"), TestCase("velocity"), TestCase("wake"), TestCase("disable-sleep")]
    public void PhysicalInputsRestoreTheExistingContact(string action)
    {
        var scene = new Scene();
        scene.Sleep();
        var contact = scene.Contact;
        switch (action)
        {
            case "impulse": scene.Physics.ApplyLinearImpulse(scene.A.Uid, Vector2.UnitX); break;
            case "force": scene.Physics.ApplyForce(scene.A.Uid, Vector2.UnitX); break;
            case "velocity": scene.Physics.SetLinearVelocity(scene.A.Uid, Vector2.UnitX); break;
            case "disable-sleep": scene.Physics.SetSleepingAllowed(scene.A.Uid, scene.A.Body, false); break;
            default: scene.Physics.WakeBody(scene.A.Uid); break;
        }
        Assert.That(scene.A.Body.Awake, Is.True);
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        Assert.That(scene.Physics.ActiveContactCount, Is.EqualTo(1));
        Assert.That(scene.A.Body.DormantGridContactCount, Is.Zero);
        Assert.That(scene.B.Body.DormantGridContactCount, Is.Zero);
        Assert.That(scene.Contact, Is.SameAs(contact));
    }

    [TestCase(false), TestCase(true)]
    public void DirectMovementOfEitherBodyValidatesGeometryEvenWithoutAnImpulse(bool moveStaticBody)
    {
        var scene = new Scene();
        scene.Sleep();
        var moved = moveStaticBody ? scene.B : scene.A;
        scene.Xforms.SetLocalPosition(moved.Uid, new Vector2(6.5f, 1.5f));
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        scene.Physics.CollideContacts();
        Assert.That(scene.A.Fixture.Contacts, Is.Empty);
        Assert.That(scene.B.Fixture.Contacts, Is.Empty);
    }

    [Test]
    public void ShapeChangesInvalidateDormantGeometry()
    {
        var scene = new Scene();
        scene.Sleep();
        scene.Physics.SetPosition(scene.B.Uid, "body", scene.B.Fixture,
            (PhysShapeCircle)scene.B.Fixture.Shape, new Vector2(4, 0));
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        scene.Physics.CollideContacts();
        Assert.That(scene.A.Fixture.Contacts, Is.Empty);
    }

    [Test]
    public void RefilteringReactivatesBeforeEitherBodyWakes()
    {
        var scene = new Scene();
        scene.Sleep();
        scene.Physics.SetCollisionMask(scene.A.Uid, "body", scene.A.Fixture, 0);
        scene.Physics.SetCollisionMask(scene.B.Uid, "body", scene.B.Fixture, 0);
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        scene.Physics.CollideContacts();
        Assert.That(scene.A.Fixture.Contacts, Is.Empty);
        Assert.That(scene.B.Fixture.Contacts, Is.Empty);
    }

    [TestCase("fixture"), TestCase("body"), TestCase("grid")]
    public void TeardownReleasesDormantIndices(string kind)
    {
        var scene = new Scene();
        scene.Sleep();
        if (kind == "fixture")
            scene.Fixtures.DestroyFixture(scene.A.Uid, "body", scene.A.Fixture);
        else
            scene.Entities.DeleteEntity(kind == "grid" ? scene.Grid.Owner : scene.A.Uid);
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        Assert.That(scene.A.Body.DormantGridContactCount, Is.Zero);
        Assert.That(scene.B.Body.DormantGridContactCount, Is.Zero);
        Assert.That(scene.A.Fixture.Contacts, Is.Empty);
    }

    [Test]
    public void UnanchoringRestoresTraversalWithoutWakingAllCargo()
    {
        var scene = new Scene();
        scene.Sleep();
        scene.Physics.SetBodyType(scene.Grid, BodyType.Dynamic);
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        Assert.That(scene.A.Body.Awake, Is.False);
        scene.Physics.CollideContacts();
        scene.Physics.CollideContacts();
        Assert.That(scene.Physics.ActiveContactCount, Is.EqualTo(1));
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
    }

    [Test]
    public void RestingCargoRechecksTheCarrierWhenItBecomesStaticAgain()
    {
        var scene = new Scene();
        scene.Physics.SetBodyType(scene.Grid, BodyType.Dynamic);
        scene.Sleep(expectDormant: false);
        var contact = scene.Contact;
        Assert.That(scene.Physics.ActiveContactCount, Is.EqualTo(1));
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);

        scene.Physics.SetBodyType(scene.Grid, BodyType.Static);
        scene.Physics.CollideContacts();
        Assert.That(scene.Contact, Is.SameAs(contact));
        Assert.That(scene.Physics.DormantGridContactCount, Is.EqualTo(1));
        Assert.That(scene.A.Body.Awake, Is.False);
    }

    [Test]
    public void MovingAStaticGridCanSleepAgainWithoutWakingCargo()
    {
        var scene = new Scene();
        scene.Sleep();
        scene.Xforms.SetLocalPosition(scene.Grid, new Vector2(30, 20));
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        scene.Physics.CollideContacts();
        scene.Sleep();
        Assert.That(scene.Physics.DormantGridContactCount, Is.EqualTo(1));
        Assert.That(scene.A.Body.Awake, Is.False);
    }

    [Test]
    public void HullBoundsChangesDoNotResumeUnchangedLocalContacts()
    {
        var scene = new Scene();
        scene.Sleep();
        scene.Maps.SetTile(scene.Grid, new Vector2i(8, 1), new Tile(1));
        scene.Entities.System<SharedBroadphaseSystem>().FindNewContacts();
        Assert.That(scene.Physics.DormantGridContactCount, Is.EqualTo(1));
        Assert.That(scene.A.Body.Awake, Is.False);
    }

    [Test]
    public void CrossGridContactsKeepTheOriginalTraversal()
    {
        var scene = new Scene();
        var other = scene.Maps.CreateGridEntity(scene.Map);
        scene.Maps.SetTile(other, new Vector2i(1, 1), new Tile(1));
        scene.Xforms.SetCoordinates(scene.A.Uid, new EntityCoordinates(other, new Vector2(1.5f, 1.5f)));
        // Recreate explicitly if the broadphase transfer invalidated the previous pair.
        scene.Physics.AddPair("body", "body", scene.A.Fixture.Proxies[0], scene.B.Fixture.Proxies[0]);
        scene.Sleep(expectDormant: false);
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        Assert.That(scene.Physics.ActiveContactCount, Is.EqualTo(1));
    }

    [Test]
    public void DisablingTheOptimizationRestoresTheOriginalTraversal()
    {
        var scene = new Scene();
        scene.Sleep();
        scene.Physics.StaticGridContactSleepEnabled = false;
        scene.Physics.CollideContacts();
        Assert.That(scene.Physics.DormantGridContactCount, Is.Zero);
        Assert.That(scene.Physics.ActiveContactCount, Is.EqualTo(1));
        scene.Physics.StaticGridContactSleepEnabled = true;
        scene.Sleep();
    }

    private readonly record struct TestBody(EntityUid Uid, PhysicsComponent Body, Fixture Fixture);

    private sealed class Scene
    {
        public readonly IEntityManager Entities;
        public readonly SharedPhysicsSystem Physics;
        public readonly SharedMapSystem Maps;
        public readonly SharedTransformSystem Xforms;
        public readonly FixtureSystem Fixtures;
        public readonly Entity<MapGridComponent> Grid;
        public readonly MapId Map;
        public readonly TestBody A;
        public readonly TestBody B;
        public Contact Contact => A.Fixture.Contacts[B.Fixture];

        public Scene(bool terrainMap = false)
        {
            var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
            Entities = sim.Resolve<IEntityManager>();
            Physics = Entities.System<SharedPhysicsSystem>();
            Maps = Entities.System<SharedMapSystem>();
            Xforms = Entities.System<SharedTransformSystem>();
            Fixtures = Entities.System<FixtureSystem>();
            var map = sim.CreateMap();
            Map = map.MapId;
            Grid = terrainMap
                ? (map.Uid, Entities.AddComponent<MapGridComponent>(map.Uid))
                : Maps.CreateGridEntity(Map);
            for (var x = 0; x < 8; x++)
            for (var y = 0; y < 4; y++)
                Maps.SetTile(Grid, new Vector2i(x, y), new Tile(1));
            A = Spawn(BodyType.Dynamic, new Vector2(1.5f, 1.5f));
            B = Spawn(BodyType.Static, new Vector2(1.75f, 1.5f));
            Physics.AddPair("body", "body", A.Fixture.Proxies[0], B.Fixture.Proxies[0]);
            Physics.WakeBody(A.Uid, body: A.Body);
            Physics.CollideContacts();
            Assert.That(Contact.IsTouching, Is.True);
        }

        public void Sleep(bool expectDormant = true)
        {
            Physics.SetAwake((A.Uid, A.Body), false);
            Physics.SetAwake((B.Uid, B.Body), false);
            Physics.CollideContacts();
            if (expectDormant)
                Assert.That(Physics.DormantGridContactCount, Is.EqualTo(1));
        }

        private TestBody Spawn(BodyType type, Vector2 position)
        {
            var uid = Entities.SpawnEntity(null, new EntityCoordinates(Grid, position));
            var xform = Entities.GetComponent<TransformComponent>(uid);
            xform.GridTraversal = false;
            Xforms.SetCoordinates(uid, new EntityCoordinates(Grid, position));
            var body = Entities.AddComponent<PhysicsComponent>(uid);
            Physics.SetBodyType(uid, type, body: body);
            var fixture = new Fixture(new PhysShapeCircle(.5f), 4, 4, false);
            Fixtures.CreateFixture(uid, "body", fixture, body: body);
            Physics.SetCanCollide(uid, true, body: body);
            return new TestBody(uid, body, fixture);
        }
    }
}
