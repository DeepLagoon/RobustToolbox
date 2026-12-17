using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Threading;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedPhysicsSystem
{
    // Discrete contact checks must sample relative hull motion well below a tile.
    private const float MaxGridSurfaceTravel = 0.5f;
    private const int MaxGridMotionSubsteps = 64;
    private readonly HashSet<EntityUid> _gridMotionCandidates = new();
    private readonly List<GridSweepBatch> _gridSweepBatches = new();
    private readonly List<Entity<MapGridComponent, PhysicsComponent, TransformComponent>> _gridSubstepGrids = new();

    private static float GridSurfaceSpeed(MapGridComponent grid, PhysicsComponent body)
    {
        var speed = body.LinearVelocity.Length() + GridAngularSurfaceSpeed(grid, body);
        return float.IsFinite(speed) ? speed : 0f;
    }

    private static float GridAngularSurfaceSpeed(MapGridComponent grid, PhysicsComponent body)
    {
        var min = Vector2.Abs(grid.LocalAABB.BottomLeft - body.LocalCenter);
        var max = Vector2.Abs(grid.LocalAABB.TopRight - body.LocalCenter);
        var radius = Vector2.Max(min, max).Length();
        return MathF.Abs(body.AngularVelocity) * radius;
    }

    private Box2 GridWorldBounds(MapGridComponent grid, TransformComponent xform)
    {
        var (position, rotation) = _transform.GetWorldPositionRotation(xform);
        return new Box2Rotated(grid.LocalAABB.Translated(position), rotation, position).CalcBoundingBox();
    }

    private int GetGridMotionSubsteps(float deltaTime, bool prediction)
    {
        var diagnostic = DiagnosticTiming;
        var started = diagnostic != null ? Stopwatch.GetTimestamp() : 0;
        var substeps = EstimateGridMotionSubsteps(deltaTime, prediction, Math.Max(1, _substeps));
        diagnostic?.Invoke("physics.estimate_substeps", Stopwatch.GetTimestamp() - started, substeps);
        return substeps;
    }

    private int EstimateGridMotionSubsteps(float deltaTime, bool prediction, int baseSteps,
        HashSet<EntityUid>? seeds = null)
    {
        var reuse = _netMan.IsServer && _cfg.GetCVar(CVars.ReuseGridSubstepCandidates);
        if (!reuse)
            return EstimateGridMotionSubstepsCore(deltaTime, prediction, baseSteps, seeds, false);

        // No move/contact/content events run between the two read-only scans.
        // Rebuild every estimate: wake, map, collision, shape and lifecycle changes
        // between substeps cannot leave an obsolete long-lived index behind.
        _gridSubstepGrids.Clear();
        try
        {
            return EstimateGridMotionSubstepsCore(deltaTime, prediction, baseSteps, seeds, true);
        }
        finally
        {
            _gridSubstepGrids.Clear();
        }
    }

    private int EstimateGridMotionSubstepsCore(float deltaTime, bool prediction, int baseSteps,
        HashSet<EntityUid>? seeds, bool reuse)
    {
        var detail = DetailedDiagnostics ? DiagnosticTiming : null;
        var started = detail != null ? Stopwatch.GetTimestamp() : 0;
        var scanned = 0;
        var eligible = 0;
        var maxGridSpeed = 0f;
        var grids = EntityQueryEnumerator<MapGridComponent, PhysicsComponent>();
        while (grids.MoveNext(out var uid, out var grid, out var body))
        {
            scanned++;
            if (!body.Awake || !body.CanCollide || prediction && !body.Predict)
                continue;
            eligible++;
            // Distant parts of a rotating hull can move quickly even with zero linear speed.
            maxGridSpeed = MathF.Max(maxGridSpeed, GridSurfaceSpeed(grid, body));
            if (reuse && XformQuery.TryComp(uid, out var xform) && xform.MapUid != null)
                _gridSubstepGrids.Add((uid, grid, body, xform));
        }
        detail?.Invoke("physics.substeps.grid_scan", Stopwatch.GetTimestamp() - started, scanned);
        detail?.Invoke("counter.physics.substeps.grids_scanned", 0, scanned);
        detail?.Invoke("counter.physics.substeps.grids_eligible", 0, eligible);

        if (maxGridSpeed <= 0f || deltaTime <= 0f)
            return baseSteps;

        // On sparse maps the extra gather and worker barrier can cost more than the queries.
        var parallel = scanned >= 384 && eligible >= 64 && !prediction && _netMan.IsServer &&
                       _parallel.ParallelProcessCount > 1;
        var maxOtherSpeedSquared = 0f;
        started = detail != null ? Stopwatch.GetTimestamp() : 0;
        scanned = 0;
        eligible = 0;
        foreach (var ent in AwakeBodies)
        {
            if (detail != null) scanned++;
            if (!ent.Comp1.CanCollide || prediction && !ent.Comp1.Predict)
                continue;
            if (detail != null) eligible++;
            var speedSquared = ent.Comp1.LinearVelocity.LengthSquared();
            if (float.IsFinite(speedSquared))
                maxOtherSpeedSquared = MathF.Max(maxOtherSpeedSquared, speedSquared);
        }
        detail?.Invoke("physics.substeps.awake_speed_scan", Stopwatch.GetTimestamp() - started, scanned);
        detail?.Invoke("counter.physics.substeps.awake_scanned", 0, scanned);
        detail?.Invoke("counter.physics.substeps.awake_eligible", 0, eligible);

        var maxOtherSpeed = MathF.Max(maxGridSpeed, MathF.Sqrt(maxOtherSpeedSquared));
        var travel = (maxGridSpeed + maxOtherSpeed) * deltaTime;
        var required = MathF.Ceiling(travel / MaxGridSurfaceTravel);
        if (required <= baseSteps)
            return baseSteps;

        // The world maximum is only a conservative broadphase search radius. A
        // distant projectile must not select the step count for an unrelated hull.
        var minRelativeSpeed = baseSteps * MaxGridSurfaceTravel / deltaTime;
        started = detail != null ? Stopwatch.GetTimestamp() : 0;
        var sweep = new GridSweep(EntityManager.System<SharedMapSystem>(), travel + MaxGridSurfaceTravel,
            deltaTime, minRelativeSpeed, seeds != null, detail != null);
        if (!parallel || !TryParallelGridSweep(in sweep, seeds, reuse, out var relativeSpeed))
            relativeSpeed = GetNearbyGridCollisionSpeed(in sweep, prediction, seeds, reuse);
        detail?.Invoke("physics.substeps.neighbor_search", Stopwatch.GetTimestamp() - started, seeds?.Count ?? 0);
        required = MathF.Ceiling(relativeSpeed * deltaTime / MaxGridSurfaceTravel);

        // Preserve configured stepping and bound additional work at extreme admin velocities.
        return Math.Max(baseSteps, (int) Math.Clamp(required, 1f, MaxGridMotionSubsteps));
    }

    private readonly record struct GridSweep(SharedMapSystem Maps, float Padding, float DeltaTime,
        float MinRelativeSpeed, bool CollectSeeds, bool CountCandidates);

    private sealed class GridSweepBatch
    {
        public readonly HashSet<EntityUid> Candidates = new();
        public readonly HashSet<EntityUid> Seeds = new();
        public int Start, End, GridCandidates, BodyCandidates;
        public float MaxSpeed;
        public bool Complete;
    }

    private readonly record struct GridSweepJob(SharedPhysicsSystem Physics, GridSweep Sweep) : IParallelRobustJob
    {
        public void Execute(int index)
        {
            var batch = Physics._gridSweepBatches[index];
            batch.MaxSpeed = Physics.GetNearbyGridCollisionSpeed(Sweep, false,
                Sweep.CollectSeeds ? batch.Seeds : null, true, batch);
        }
    }

    private bool TryParallelGridSweep(in GridSweep sweep, HashSet<EntityUid>? seeds, bool reuse,
        out float maxSpeed)
    {
        maxSpeed = 0f;
        try
        {
            var scanned = _gridSubstepGrids.Count;
            // With candidate reuse disabled, preserve the order of the three-component query.
            if (!reuse)
            {
                var query = EntityQueryEnumerator<MapGridComponent, PhysicsComponent, TransformComponent>();
                while (query.MoveNext(out var uid, out var grid, out var body, out var xform))
                {
                    scanned++;
                    if (body.Awake && body.CanCollide && xform.MapUid != null)
                        _gridSubstepGrids.Add((uid, grid, body, xform));
                }
            }

            var length = _gridSubstepGrids.Count;
            if (length < 64)
                return false;

            var size = Math.Clamp(length / _parallel.ParallelProcessCount / 2, 8, 64);
            var count = (length + size - 1) / size;
            for (var i = 0; i < count; i++)
            {
                if (i == _gridSweepBatches.Count)
                    _gridSweepBatches.Add(new GridSweepBatch());
                var batch = _gridSweepBatches[i];
                batch.Start = i * size;
                batch.End = Math.Min(batch.Start + size, length);
                batch.Seeds.Clear();
                batch.Complete = false;
            }

            _parallel.ProcessNow(new GridSweepJob(this, sweep), count);

            // Never publish partial results. A worker can defer a query that needs ECS events.
            for (var i = 0; i < count; i++)
            {
                if (!_gridSweepBatches[i].Complete)
                    return false;
            }

            // Contiguous batches preserve first-insertion order for local substeps.
            var grids = 0;
            var bodies = 0;
            for (var i = 0; i < count; i++)
            {
                var batch = _gridSweepBatches[i];
                maxSpeed = MathF.Max(maxSpeed, batch.MaxSpeed);
                seeds?.UnionWith(batch.Seeds);
                grids += batch.GridCandidates;
                bodies += batch.BodyCandidates;
            }

            if (sweep.CountCandidates)
            {
                ReportGridSweep(scanned, length, grids, bodies);
                DiagnosticTiming?.Invoke("counter.physics.substeps.parallel_batches", 0, count);
            }
            return true;
        }
        finally
        {
            if (!reuse)
                _gridSubstepGrids.Clear();
        }
    }

    private float GetNearbyGridCollisionSpeed(in GridSweep sweep, bool prediction,
        HashSet<EntityUid>? seeds, bool reuse, GridSweepBatch? batch = null)
    {
        var (maps, padding, deltaTime, minRelativeSpeed, _, countCandidates) = sweep;
        var candidates = batch?.Candidates ?? _gridMotionCandidates;
        var scanned = 0;
        var searched = 0;
        var gridCandidates = 0;
        var bodyCandidates = 0;
        var maxRelativeSpeed = 0f;
        var grids = reuse ? default : EntityQueryEnumerator<MapGridComponent, PhysicsComponent, TransformComponent>();
        var gridIndex = batch?.Start ?? 0;
        var end = batch?.End ?? _gridSubstepGrids.Count;
        while (true)
        {
            EntityUid uid;
            MapGridComponent grid;
            PhysicsComponent body;
            TransformComponent xform;
            if (reuse)
            {
                if (gridIndex == end) break;
                (uid, grid, body, xform) = _gridSubstepGrids[gridIndex++];
            }
            else
            {
                if (!grids.MoveNext(out uid, out var nextGrid, out var nextBody, out var nextXform))
                    break;
                grid = nextGrid;
                body = nextBody;
                xform = nextXform;
            }
            if (countCandidates) scanned++;
            if (!body.Awake || !body.CanCollide || prediction && !body.Predict || xform.MapUid == null)
                continue;
            if (countCandidates) searched++;
            var angularSpeed = GridAngularSurfaceSpeed(grid, body);
            var bounds = GridWorldBounds(grid, xform);
            // Work in this grid's translating frame. Sweeping the other bounds
            // by relative velocity excludes receding and parallel-moving bodies.
            // Radius * angular travel conservatively covers rotating hull corners.
            var sweptBounds = bounds.Enlarged(angularSpeed * deltaTime + MaxGridSurfaceTravel);
            var state = (Physics: this, Owner: uid, Bounds: sweptBounds,
                Velocity: body.LinearVelocity, AngularSpeed: angularSpeed,
                DeltaTime: deltaTime, Prediction: prediction, MinRelative: minRelativeSpeed,
                Seeds: seeds, MaxRelative: 0f, CountCandidates: countCandidates, Candidates: 0);
            maps.FindGridsIntersecting(xform.MapID, bounds.Enlarged(padding), ref state,
                static (EntityUid other, MapGridComponent otherGrid,
                    ref (SharedPhysicsSystem Physics, EntityUid Owner, Box2 Bounds, Vector2 Velocity, float AngularSpeed,
                        float DeltaTime, bool Prediction, float MinRelative, HashSet<EntityUid>? Seeds,
                        float MaxRelative, bool CountCandidates, int Candidates) state) =>
                {
                    if (state.CountCandidates) state.Candidates++;
                    if (other == state.Owner)
                        return true;
                    var otherVelocity = Vector2.Zero;
                    var otherAngular = 0f;
                    if (state.Physics.PhysicsQuery.TryGetComponent(other, out var otherBody))
                    {
                        if (!otherBody.CanCollide)
                            return true;
                        if (otherBody.Awake && (!state.Prediction || otherBody.Predict))
                        {
                            otherVelocity = otherBody.LinearVelocity;
                            otherAngular = GridAngularSurfaceSpeed(otherGrid, otherBody);
                        }
                    }
                    var relativeVelocity = otherVelocity - state.Velocity;
                    var relativeSpeed = relativeVelocity.Length() + state.AngularSpeed + otherAngular;
                    if (!float.IsFinite(relativeSpeed) || relativeSpeed <= (state.Seeds == null ? state.MaxRelative : state.MinRelative))
                        return true;

                    var otherBounds = state.Physics.GridWorldBounds(otherGrid, state.Physics.XformQuery.GetComponent(other));
                    if (SweepsIntoBounds(state.Bounds, otherBounds.Enlarged(otherAngular * state.DeltaTime),
                        relativeVelocity * state.DeltaTime))
                    {
                        state.MaxRelative = MathF.Max(state.MaxRelative, relativeSpeed);
                        state.Seeds?.Add(state.Owner);
                        state.Seeds?.Add(other);
                    }
                    return true;
                }, approx: true, includeMap: false);
            gridCandidates += state.Candidates;
            // The map broadphase also contains debris that is not itself a grid. Children
            // of this grid live in its own broadphase, so they do not trigger this query.
            maxRelativeSpeed = MathF.Max(maxRelativeSpeed, state.MaxRelative);
            candidates.Clear();
            _lookup.GetLocalEntitiesIntersecting(xform.MapUid.Value, bounds.Enlarged(padding), candidates,
                LookupFlags.Dynamic | LookupFlags.Static | LookupFlags.Approximate);
            if (countCandidates) bodyCandidates += candidates.Count;
            foreach (var other in candidates)
            {
                if (other == uid || _gridQuery.HasComp(other) ||
                    !PhysicsQuery.TryGetComponent(other, out var otherBody) || !otherBody.CanCollide)
                    continue;
                var otherVelocity = otherBody.Awake && (!prediction || otherBody.Predict)
                    ? otherBody.LinearVelocity : Vector2.Zero;
                var relativeVelocity = otherVelocity - body.LinearVelocity;
                var relativeSpeed = relativeVelocity.Length() + angularSpeed;
                if (!float.IsFinite(relativeSpeed) || relativeSpeed <= (seeds == null ? maxRelativeSpeed : minRelativeSpeed))
                    continue;
                // GetWorldAABB can raise WorldAABBEvent for entities without fixtures.
                // Keep all container and event paths on the tick thread.
                Box2 otherBounds;
                if (batch == null)
                    otherBounds = _lookup.GetWorldAABB(other);
                else
                {
                    if (!XformQuery.TryComp(other, out var otherXform) || !_fixturesQuery.HasComp(other) ||
                        _containerSystem.TryGetOuterContainer(other, otherXform, out _))
                        return 0f;

                    var (position, rotation) = _transform.GetWorldPositionRotation(otherXform);
                    otherBounds = _lookup.GetAABBNoContainer(other, position, rotation);
                }

                if (SweepsIntoBounds(sweptBounds, otherBounds, relativeVelocity * deltaTime))
                {
                    maxRelativeSpeed = MathF.Max(maxRelativeSpeed, relativeSpeed);
                    seeds?.Add(uid);
                    seeds?.Add(other);
                }
            }
        }
        candidates.Clear();
        if (batch != null)
        {
            batch.GridCandidates = gridCandidates;
            batch.BodyCandidates = bodyCandidates;
            batch.Complete = true;
        }
        else if (countCandidates)
            ReportGridSweep(scanned, searched, gridCandidates, bodyCandidates);
        return maxRelativeSpeed;
    }

    private void ReportGridSweep(int scanned, int searched, int gridCandidates, int bodyCandidates)
    {
        var detail = DiagnosticTiming;
        detail?.Invoke("counter.physics.substeps.neighbor_grids_scanned", 0, scanned);
        detail?.Invoke("counter.physics.substeps.neighbor_grids_searched", 0, searched);
        detail?.Invoke("counter.physics.substeps.grid_candidates", 0, gridCandidates);
        detail?.Invoke("counter.physics.substeps.body_candidates", 0, bodyCandidates);
    }

    // The union of the start and end boxes contains empty corners on a diagonal path.
    // Both axes must overlap at the same time for the pair to request smaller steps.
    private static bool SweepsIntoBounds(Box2 bounds, Box2 moving, Vector2 displacement)
    {
        var start = 0f;
        var end = 1f;
        return OverlapsDuringSweep(bounds.Left - moving.Right, bounds.Right - moving.Left, displacement.X, ref start, ref end)
            && OverlapsDuringSweep(bounds.Bottom - moving.Top, bounds.Top - moving.Bottom, displacement.Y, ref start, ref end);
    }

    private static bool OverlapsDuringSweep(float min, float max, float displacement, ref float start, ref float end)
    {
        if (displacement == 0f)
            return min <= 0f && max >= 0f;

        var entry = min / displacement;
        var exit = max / displacement;
        start = MathF.Max(start, MathF.Min(entry, exit));
        end = MathF.Min(end, MathF.Max(entry, exit));
        return start <= end;
    }
}
