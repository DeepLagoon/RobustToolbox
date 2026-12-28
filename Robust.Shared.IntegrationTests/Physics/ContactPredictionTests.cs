using System.Collections.Generic;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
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
public sealed partial class ContactPredictionTests
{
    private const float Step = 1f / 30;
    private SharedPhysicsSystem _physics = default!;
    private IEntityManager _entities = default!;
    private IConfigurationManager _cfg = default!;
    private EntityUid _map;

    [SetUp]
    public void SetUp()
    {
        var sim = RobustServerSimulation.NewSimulation()
            .RegisterComponents(factory => factory.RegisterClass<PredictionFilterComponent>())
            .RegisterEntitySystems(factory => factory.LoadExtraSystemType<FilterSystem>())
            .InitializeInstance();
        _entities = sim.Resolve<IEntityManager>();
        _physics = _entities.System<SharedPhysicsSystem>();
        _cfg = sim.Resolve<IConfigurationManager>();
        _cfg.SetCVar(CVars.NetTickrate, 30);
        _cfg.SetCVar(CVars.TargetMinimumTickrate, 30);
        _cfg.SetCVar(CVars.MaxLinVelocity, 100f);
        _map = sim.CreateMap().Uid;
    }

    private EntityUid Box(float x, float y, float vx = 0, bool stationary = false, int mask = 1,
        bool hard = true, float density = 1)
    {
        var uid = _entities.SpawnAttachedTo(null, new EntityCoordinates(_map, new Vector2(x, y)));
        var body = _entities.AddComponent<PhysicsComponent>(uid);
        var shape = new PolygonShape();
        shape.SetAsBox(.1f, .1f);
        _physics.SetBodyType(uid, stationary ? BodyType.Static : BodyType.Dynamic, body: body);
        _entities.System<FixtureSystem>().CreateFixture(uid, "box", new Fixture(shape, mask, mask, hard, density), body: body);
        _physics.SetCanCollide(uid, true, body: body);
        if (!stationary)
        {
            _physics.SetLinearDamping(uid, body, 0);
            _physics.WakeBody(uid, body: body);
            _physics.SetLinearVelocity(uid, new Vector2(vx, 0), body: body);
        }

        return uid;
    }

    private float X(EntityUid uid) => _entities.GetComponent<TransformComponent>(uid).LocalPosition.X;
    private PhysicsComponent Body(EntityUid uid) => _entities.GetComponent<PhysicsComponent>(uid);

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public void StopsCrossingAndLetsNextStepResolveImpact(bool stationary, bool sleeping)
    {
        var wall = Box(0, 0, stationary: stationary);
        if (sleeping)
            _physics.SetAwake((wall, Body(wall)), false);

        var shot = Box(-.5f, 0, 30);
        _physics.Update(Step);
        Assert.That(X(shot), Is.InRange(-.21f, -.18f));
        Assert.That(X(wall), Is.Zero);
        Assert.That(Body(shot).LinearVelocity.X, Is.EqualTo(30).Within(.001));
        _physics.Update(Step);
        Assert.That(_physics.GetContactingEntities(shot), Does.Contain(wall));
        Assert.That(Body(shot).LinearVelocity.X, Is.LessThan(29));
    }

    [Test]
    public void OpposingBodiesKeepCentreOfMass()
    {
        var a = Box(-.5f, 0, 30);
        var b = Box(.5f, 0, -30, density: 3);
        _physics.Update(Step);
        Assert.That(X(b) - X(a), Is.InRange(.18f, .21f));
        Assert.That((X(a) + 3 * X(b)) / 4, Is.EqualTo(-.25f).Within(.0001f));
    }

    [TestCase(32, true)]
    [TestCase(33, false)]
    public void FastBodyLimitIsInclusive(int count, bool corrected)
    {
        var shot = Box(-.5f, 0, 30);
        Box(0, 0, stationary: true);
        for (var i = 1; i < count; i++)
            Box(0, i, 30);

        _physics.Update(Step);
        Assert.That(X(shot) < 0, Is.EqualTo(corrected));
    }

    [Test]
    public void StopsAtEightCorrectionsAndFallsBackOnAmbiguousTargets()
    {
        var shots = new List<EntityUid>();
        for (var i = 0; i < 10; i++)
        {
            shots.Add(Box(-.5f, i, 30));
            Box(0, i, stationary: true);
        }

        Box(.35f, 0, stationary: true);
        _physics.Update(Step);
        Assert.That(X(shots[0]), Is.Positive);
        Assert.That(shots.FindAll(uid => X(uid) < 0), Has.Count.EqualTo(8));
    }

    [Test]
    public void GridPreparedMovesAreInvalidatedAfterCorrection()
    {
        _cfg.SetCVar(CVars.PrepareFixtureMoves, true);
        var maps = _entities.System<SharedMapSystem>();
        var grid = maps.CreateGridEntity(_entities.GetComponent<TransformComponent>(_map).MapID);
        for (var x = -2; x <= 2; x++)
            maps.SetTile(grid, new Robust.Shared.Maths.Vector2i(x, 0), new Tile(1));

        var map = _map;
        _map = grid.Owner;
        var shot = Box(-.5f, .5f, 30);
        var wall = Box(0, .5f, stationary: true);
        _map = map;
        for (var i = 0; i < 260; i++)
            Box(10, i);

        _physics.Update(Step);
        Assert.That(X(shot), Is.InRange(-.21f, -.18f));
        _physics.Update(Step);
        Assert.That(_physics.GetContactingEntities(shot), Does.Contain(wall));
    }

    [Test]
    public void FiltersAndFreeFlightAreRespected()
    {
        var shots = new List<EntityUid>();
        for (var i = 0; i < 6; i++)
            shots.Add(Box(-.5f, i, 30));

        Box(0, 0, stationary: true, hard: false);
        Box(0, 1, stationary: true, mask: 2);
        Box(0, 2.3f, stationary: true);
        var veto = Box(0, 3, stationary: true);
        Box(0, 4, stationary: true);
        Box(0, 5, stationary: true);
        _entities.AddComponent<PredictionFilterComponent>(veto);
        _entities.AddComponent<PredictionFilterComponent>(shots[4]);

        _physics.Update(Step);
        for (var i = 0; i < 5; i++)
            Assert.That(X(shots[i]), Is.EqualTo(.5f).Within(.001), $"Lane {i}");
        Assert.That(X(shots[5]), Is.Negative);
        Assert.That(_entities.System<FilterSystem>().Calls, Is.Zero);
    }

    [TestCase(32, true)]
    [TestCase(33, false)]
    public void ContactLimitIsInclusive(int count, bool corrected)
    {
        var shot = Box(-.5f, 0, 30);
        Box(0, 0, stationary: true);
        for (var i = 1; i <= count; i++)
        {
            Box(2, i);
            Box(2.19f, i, stationary: true);
        }

        _physics.Update(Step);
        Assert.That(X(shot) < 0, Is.EqualTo(corrected));
    }

    [Test]
    public void QueryOverflowDiscardsEarlierCorrections()
    {
        var shot = Box(-.5f, 0, 30);
        Box(0, 0, stationary: true);
        Box(-.5f, 1, 30);
        for (var i = 0; i < 100; i++)
            Box(0, 1, stationary: true, mask: 2);

        _physics.Update(Step);
        Assert.That(X(shot), Is.EqualTo(.5f).Within(.001));
    }

    [TestCase(128, true, true)]
    [TestCase(129, true, false)]
    [TestCase(128, false, false)]
    public void InlineSolveCountsMovingBodies(int count, bool enabled, bool inline)
    {
        _cfg.SetCVar(CVars.InlineSmallIslandSolves, enabled);
        for (var i = 0; i < count; i++)
            Box(0, i, 1);

        // These occupy solver slots without contributing to the motion limit.
        for (var i = 0; i < 80; i++)
            Box(10, i);

        var observed = -1;
        _physics.DetailedDiagnostics = true;
        _physics.DiagnosticTiming += (key, _, value) =>
        {
            if (key == "counter.physics.island_solves.inline")
                observed = value;
        };
        _physics.Update(Step);
        Assert.That(observed, Is.EqualTo(inline ? 1 : 0));
    }

    [Test]
    public void IdleBatchesClearReusedResultsAndRespondToForces()
    {
        var ids = new List<EntityUid>();
        _cfg.SetCVar(CVars.PrepareFixtureMoves, true);
        for (var i = 0; i < 300; i++)
        {
            var uid = Box(0, i, 2);
            _physics.SetSleepingAllowed(uid, Body(uid), false);
            ids.Add(uid);
        }

        _physics.Update(Step);
        foreach (var uid in ids)
            _physics.SetLinearVelocity(uid, Vector2.Zero, body: Body(uid));

        _physics.Update(Step);
        foreach (var uid in ids)
        {
            Assert.That(X(uid), Is.EqualTo(2 * Step).Within(.00001));
            Assert.That(Body(uid).LinearVelocity, Is.EqualTo(Vector2.Zero));
        }

        var first = ids[0];
        _physics.ApplyForce(first, Vector2.UnitX, body: Body(first));
        _physics.Update(Step);
        Assert.That(X(first), Is.GreaterThan(2 * Step));
        Assert.That(X(ids[1]), Is.EqualTo(2 * Step).Within(.00001));
    }

    [TestCase(true, true, .14f, true)]
    [TestCase(true, true, .04f, false)]
    [TestCase(true, true, .65f, true)]
    [TestCase(false, true, .14f, false)]
    [TestCase(true, false, .65f, false)]
    public void MapEntryOnlyClipsDeepOrThroughHits(bool grids, bool prediction, float end, bool corrected)
    {
        _cfg.SetCVar(CVars.PredictGridContacts, grids);
        _cfg.SetCVar(CVars.AdaptiveContactPrediction, prediction);
        var maps = _entities.System<SharedMapSystem>();
        var grid = maps.CreateGridEntity(_entities.GetComponent<TransformComponent>(_map).MapID);
        maps.SetTile(grid, new Robust.Shared.Maths.Vector2i(0, 0), new Tile(1));
        var map = _map;
        _map = grid.Owner;
        var wall = Box(.15f, .5f, stationary: true, mask: 2);
        _map = map;
        var shot = Box(-.5f, .5f, (end + .5f) / Step, mask: 2);
        _physics.Update(Step);
        var transform = _entities.System<SharedTransformSystem>();
        Assert.That(transform.GetWorldPosition(shot).X, Is.EqualTo(corrected ? -.046f : end).Within(.002));
        if (corrected)
        {
            _physics.Update(Step);
            Assert.That(_physics.GetContactingEntities(shot), Does.Contain(wall));
        }
    }

    [Test]
    public void TwoDecksDoNotChooseByTreeOrder()
    {
        var maps = _entities.System<SharedMapSystem>();
        var map = _map;
        for (var i = 0; i < 2; i++)
        {
            var grid = maps.CreateGridEntity(_entities.GetComponent<TransformComponent>(map).MapID);
            maps.SetTile(grid, new Robust.Shared.Maths.Vector2i(0, 0), new Tile(1));
            _map = grid.Owner;
            Box(.15f + i * .3f, .5f, stationary: true, mask: 2);
        }

        _map = map;
        var shot = Box(-.5f, .5f, 36, mask: 2);
        _physics.Update(Step);
        Assert.That(_entities.System<SharedTransformSystem>().GetWorldPosition(shot).X,
            Is.EqualTo(.7f).Within(.002));
    }

    private void AddRowBackground(int idle, int moving)
    {
        for (var i = 0; i < idle; i++)
        {
            var uid = Box(10, i);
            _physics.SetSleepingAllowed(uid, Body(uid), false);
        }

        for (var i = 0; i < moving; i++)
            Box(-10, i, 12);
    }

    [TestCase(256, 300, true, true)]
    [TestCase(256, 301, true, false)]
    [TestCase(255, 300, true, false)]
    [TestCase(256, 300, false, false)]
    public void DenseRowLimitsAreInclusive(int idle, int remaining, bool enabled, bool eligible)
    {
        // Exercise the original small solve independently of the moving extension.
        _cfg.SetCVar(CVars.PredictMovingRows, false);
        _cfg.SetCVar(CVars.PredictContactRows, enabled);
        _cfg.SetCVar(CVars.PrepareFixtureMoves, true);
        AddRowBackground(idle, remaining - 2);
        var a = Box(-.5f, 0, 30);
        var b = Box(.5f, .075f, -30, density: 3);
        var counters = new Dictionary<string, int>();
        _physics.DetailedDiagnostics = true;
        _physics.DiagnosticTiming += (key, _, n) => counters[key] = n;
        _physics.Update(Step);

        Assert.That(counters["counter.physics.rows.omitted"], Is.EqualTo(enabled ? idle : 0));
        Assert.That(counters["counter.physics.rows.eligible"], Is.EqualTo(eligible ? 1 : 0));
        Assert.That(counters["counter.physics.rows.corrected"], Is.EqualTo(eligible ? 2 : 0));
        Assert.That(counters["counter.physics.island_solves.inline"], Is.EqualTo(eligible ? 1 : 0));
        Assert.That(X(b) - X(a), Is.EqualTo(eligible ? .196f : -1f).Within(.0001));
        Assert.That((X(a) + 3 * X(b)) / 4, Is.EqualTo(-.25f).Within(.0001));
        Assert.That(Body(a).LinearVelocity.X, Is.EqualTo(30).Within(.0001));
    }

    [TestCase(301, true, true, true)]
    [TestCase(1024, true, true, true)]
    [TestCase(1025, true, true, false)]
    [TestCase(301, false, true, false)]
    [TestCase(301, true, false, false)]
    public void MovingRowLimitAndSwitches(int count, bool rows, bool moving, bool correct)
    {
        _cfg.SetCVar(CVars.PredictContactRows, rows);
        _cfg.SetCVar(CVars.PredictMovingRows, moving);
        _cfg.SetCVar(CVars.PrepareFixtureMoves, true);
        // Quarter-metre bins spaced five apart distribute over all horizontal
        // buckets. Keep the comparison budget independent of the body limit.
        for (var i = 0; i < count - 2; i++)
            Box(-10, i * 1.25f, 12);

        var a = Box(-.5f, 0, 30);
        var b = Box(.5f, .075f, -30, density: 3);
        var counters = new Dictionary<string, int>();
        _physics.DetailedDiagnostics = true;
        _physics.DiagnosticTiming += (key, _, n) => counters[key] = n;
        _physics.Update(Step);

        Assert.That(counters["counter.physics.rows.extended"], Is.EqualTo(correct ? 1 : 0));
        Assert.That(counters["counter.physics.rows.axes"], Is.EqualTo(correct ? 1 : 0));
        Assert.That(counters["counter.physics.rows.corrected"], Is.EqualTo(correct ? 2 : 0));
        Assert.That(X(b) - X(a), Is.EqualTo(correct ? .196f : -1f).Within(.0001));
        Assert.That((X(a) + 3 * X(b)) / 4, Is.EqualTo(-.25f).Within(.0001));
        Assert.That(_entities.System<EntityLookupSystem>().FixtureRefitLimit, Is.Zero);
    }

    [Test]
    public void MovingRowComparisonBudgetAbortsBeforeWriting()
    {
        // Distinct lanes deliberately hash to a single bucket.
        for (var i = 0; i < 512; i++)
            Box(-10, i * 103 % 512 * 32, 12);

        var a = Box(-.5f, 0, 30);
        var b = Box(.5f, 0, -30);
        _physics.Update(Step);
        Assert.That(X(b) - X(a), Is.EqualTo(-1f).Within(.0001));
    }

    [TestCase(4.5f, -4.5f, 0)]
    [TestCase(6f, -2f, 0)]
    [TestCase(6f, 4f, 0)]
    [TestCase(6f, -4f, 2)]
    public void MovingRowsRequireOpposingTravelAndPeak(float positive, float negative, int axes)
    {
        for (var i = 0; i < 40; i++)
        {
            var uid = Box(i * 2, 0);
            _physics.SetLinearVelocity(uid, new Vector2(0, i % 2 == 0 ? positive : negative), body: Body(uid));
        }

        // A touching static body's world position must not activate either axis.
        Box(-10, -10, stationary: true);
        Box(-10, -9.81f);
        var mask = -1;
        _physics.DetailedDiagnostics = true;
        _physics.DiagnosticTiming += (key, _, n) =>
        {
            if (key == "counter.physics.rows.axes")
                mask = n;
        };
        _physics.Update(Step);
        Assert.That(mask, Is.EqualTo(axes));
    }

    [Test]
    public void MovingRowsIgnorePerpendicularTraffic()
    {
        // Enough collinear traffic to exhaust the comparison budget if collected.
        for (var i = 0; i < 600; i++)
        {
            var uid = Box(50, i);
            _physics.SetLinearVelocity(uid, new Vector2(0, i % 2 == 0 ? 4.5f : -4.5f), body: Body(uid));
        }

        AddRowBackground(0, 40);
        var a = Box(-.5f, 0, 30);
        var b = Box(.5f, 0, -30);
        _physics.Update(Step);
        Assert.That(X(b) - X(a), Is.EqualTo(.196f).Within(.0001));
        _physics.Update(Step);
        Assert.That(_physics.GetContactingEntities(a), Does.Contain(b));
    }

    [Test]
    public void OmittedIdleTargetStillParticipatesInSparsePrediction()
    {
        AddRowBackground(255, 0);
        var wall = Box(0, 0);
        _physics.SetSleepingAllowed(wall, Body(wall), false);
        var shot = Box(-.5f, 0, 30);
        _physics.Update(Step);
        Assert.That(X(shot), Is.InRange(-.21f, -.18f));
        _physics.Update(Step);
        Assert.That(_physics.GetContactingEntities(shot), Does.Contain(wall));
        Assert.That(Body(wall).LinearVelocity.X, Is.Positive);
    }

    [Test]
    public void VerticalRowPreservesOrderAndCentreOfMass()
    {
        AddRowBackground(256, 35);
        var a = Box(0, -.5f);
        var b = Box(.02f, 0);
        var c = Box(-.02f, .5f);
        _physics.SetLinearVelocity(a, new Vector2(0, 30), body: Body(a));
        _physics.SetLinearVelocity(b, new Vector2(0, 12), body: Body(b));
        _physics.SetLinearVelocity(c, new Vector2(0, -30), body: Body(c));
        _physics.Update(Step);
        float Y(EntityUid uid) => _entities.GetComponent<TransformComponent>(uid).LocalPosition.Y;
        Assert.That(Y(b) - Y(a), Is.EqualTo(.196f).Within(.0001));
        Assert.That(Y(c) - Y(b), Is.EqualTo(.196f).Within(.0001));
        Assert.That(Y(a) + Y(b) + Y(c), Is.EqualTo(.4f).Within(.0001));
        Assert.That(X(c), Is.EqualTo(-.02f).Within(.0001));
    }

    [Test]
    public void DenseRowsRespectWidthSensorsMasksAndCustomFilters()
    {
        AddRowBackground(256, 35);
        var shots = new List<EntityUid>();
        for (var i = 0; i < 5; i++)
            shots.Add(Box(-.5f, i - .11f, 30));

        Box(.5f, .11f, -30);
        Box(.5f, .89f, -30, mask: 2);
        Box(.5f, 1.89f, -30, hard: false);
        var veto = Box(.5f, 2.89f, -30);
        _entities.AddComponent<PredictionFilterComponent>(veto);
        Box(.5f, 3.95f, -30);

        _physics.Update(Step);
        for (var i = 0; i < 4; i++)
            Assert.That(X(shots[i]), Is.EqualTo(.5f).Within(.0001), $"Lane {i}");
        Assert.That(X(shots[4]), Is.Negative);
        Assert.That(_entities.System<FilterSystem>().Calls, Is.Zero);
    }

    [Test]
    public void OverlongRowIsNotPartiallyProjected()
    {
        AddRowBackground(256, 0);
        var a = Box(0, 0, 30);
        for (var i = 1; i < 33; i++)
            Box(i * .5f, 0, -30);

        _physics.Update(Step);
        Assert.That(X(a), Is.EqualTo(1).Within(.0001));
    }

    [Test]
    public void DisabledUsesDiscreteMovement()
    {
        _cfg.SetCVar(CVars.AdaptiveContactPrediction, false);
        var shot = Box(-.5f, 0, 30);
        Box(0, 0, stationary: true);
        _physics.Update(Step);
        Assert.That(X(shot), Is.EqualTo(.5f).Within(.001));
    }

    [Reflect(false)]
    public sealed partial class PredictionFilterComponent : Component
    {
    }

    [Reflect(false)]
    public sealed class FilterSystem : EntitySystem
    {
        public int Calls;

        public override void Initialize()
        {
            SubscribeLocalEvent<PredictionFilterComponent, PreventCollideEvent>(Filter);
        }

        private void Filter(EntityUid uid, PredictionFilterComponent component, ref PreventCollideEvent args)
        {
            Calls++;
            args.Cancelled = true;
        }
    }
}
