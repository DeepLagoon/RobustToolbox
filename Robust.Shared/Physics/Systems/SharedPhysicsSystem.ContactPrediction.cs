using System;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Events;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedPhysicsSystem
{
    // Per solve, including local grid steps. Do not query either tree in a busy pass.
    private const int PredictionLimit = 32;
    private const int PredictionProxyBudget = 96;
    private const int PredictionCorrectionBudget = 8;
    private const float PredictionMinTravel = 0.1f;
    private const float PredictionHorizon = 1.1f;
    private const float PredictionOverlap = 0.004f;
    private const int PredictionGridLimit = 8;
    private const float GridDepthFraction = 0.25f;
    private readonly Entity<BroadphaseComponent>[] _predictionGrids = new Entity<BroadphaseComponent>[PredictionGridLimit];

    private readonly PredictedMove[] _predictedMoves = new PredictedMove[PredictionLimit];

    private readonly record struct PredictionBox(FixtureProxy Proxy, EntityUid Parent, Vector2 Center, Vector2 Half);

    private struct PredictedMove
    {
        public PredictionBox Box;
        public Vector2 Delta;
        public int Index;
        public int Hits;
        public int Partner;
        public float Fraction;
        public PredictionBox Target;
        public Vector2 GridDelta;
    }

    private struct PredictionQuery
    {
        public PredictedMove[] Moves;
        public int Index;
        public int Remaining;
        public PredictionBox GridBox;
        public Vector2 GridTravel;
    }

    private struct GridQuery
    {
        public EntityUid Map;
        public Entity<BroadphaseComponent>[] Grids;
        public int Count;
    }

    // Positions are final displacements in the common parent's frame. Preserve the
    // velocities for normal collision response on the next step. Do not move an
    // entity here or run the contact filter from inside a tree traversal.
    private bool PredictContacts(Span<IslandData> islands, Vector2[] moves, float[] angles,
        EntityLookupSystem.PreparedFixtureMove[]? prepared, bool includeGrids)
    {
        Span<(int Island, int Body)> fast = stackalloc (int, int)[PredictionLimit];
        var fastCount = 0;
        var contacts = 0;
        for (var k = 0; k < islands.Length; k++)
        {
            ref readonly var island = ref islands[k];
            contacts += island.Contacts.Count;
            if (contacts > PredictionLimit)
                return false;

            var segment = moves.AsSpan(island.Offset, island.Bodies.Count);
            for (var i = 0; i < segment.Length; i++)
            {
                if (segment[i].LengthSquared() < PredictionMinTravel * PredictionMinTravel)
                    continue;

                // Static entries still contain their initial world position.
                if (island.Bodies[i].Comp1.BodyType == BodyType.Static)
                    continue;

                if (fastCount == PredictionLimit)
                    return false;

                fast[fastCount++] = (k, i);
            }
        }

        if (fastCount == 0)
            return false;

        var count = 0;
        try
        {
            foreach (var (k, i) in fast[..fastCount])
            {
                ref readonly var island = ref islands[k];
                var index = island.Offset + i;
                var ent = island.Bodies[i];
                if (ent.Comp1.BodyType != BodyType.Dynamic || !ent.Comp1.CanCollide || !ent.Comp1.Hard ||
                    angles[index] != 0 || _gridQuery.HasComp(ent.Owner) ||
                    !_fixturesQuery.TryComp(ent.Owner, out var fixtures) || fixtures.FixtureCount != 1)
                    continue;

                var iter = fixtures.Fixtures.Values.GetEnumerator();
                if (!iter.MoveNext() || iter.Current.ProxyCount != 1 ||
                    !TryPredictionBox(iter.Current.Proxies[0], out var box))
                    continue;

                _predictedMoves[count++] = new PredictedMove
                {
                    Box = box,
                    Delta = moves[index],
                    Index = index,
                    Partner = -1,
                    Fraction = 1,
                };
            }

            if (count == 0)
                return false;

            var query = new PredictionQuery { Moves = _predictedMoves, Remaining = PredictionProxyBudget };
            if (!FindPredictedContacts(count, ref query))
                return false;

            if (includeGrids && !FindGridContacts(count, ref query, islands, moves, angles))
                return false;

            return ApplyPredictedContacts(count, islands, moves, angles, prepared);
        }
        finally
        {
            // Proxies reference their bodies, transforms and fixtures.
            Array.Clear(_predictedMoves, 0, count);
        }
    }

    private static bool TryPredictionBox(FixtureProxy proxy, out PredictionBox box)
    {
        box = default;
        var xform = proxy.Xform;
        if (!proxy.Fixture.Hard || xform.LocalRotation.Theta != 0 ||
            xform.ParentUid != xform.MapUid && xform.ParentUid != xform.GridUid ||
            proxy.Fixture.Shape is not PolygonShape { VertexCount: 4 } polygon)
            return false;

        var v = polygon.Vertices;
        if (v[0].Y != v[1].Y || v[2].Y != v[3].Y || v[1].X != v[2].X || v[0].X != v[3].X)
            return false;

        box = new PredictionBox(proxy, xform.ParentUid, xform.LocalPosition + (v[0] + v[2]) * 0.5f,
            Vector2.Abs(v[2] - v[0]) * 0.5f);
        return true;
    }

    private bool FindPredictedContacts(int count, ref PredictionQuery query)
    {
        EntityUid cached = default;
        BroadphaseComponent? broadphase = null;
        for (var i = 0; i < count; i++)
        {
            ref var a = ref _predictedMoves[i];
            for (var j = i + 1; j < count; j++)
            {
                ref var b = ref _predictedMoves[j];
                if (a.Box.Parent != b.Box.Parent || !ShouldCollide(a.Box.Proxy.Fixture, b.Box.Proxy.Fixture) ||
                    !TryPredictImpact(a.Box, b.Box, a.Delta - b.Delta, out var fraction))
                    continue;

                a.Hits++;
                b.Hits++;
                a.Partner = j;
                b.Partner = i;
                a.Target = b.Box;
                b.Target = a.Box;
                a.Fraction = b.Fraction = fraction;
            }

            if (cached != a.Box.Parent)
            {
                cached = a.Box.Parent;
                TryComp(cached, out broadphase);
            }

            if (broadphase == null)
                return false;

            var end = a.Box.Center + PredictionHorizon * a.Delta;
            var bounds = new Box2(Vector2.Min(a.Box.Center, end) - a.Box.Half,
                Vector2.Max(a.Box.Center, end) + a.Box.Half);
            query.Index = i;
            broadphase.StaticTree.QueryAabb(ref query, CheckStationaryTarget, bounds, true);
            if (query.Remaining >= 0)
                broadphase.DynamicTree.QueryAabb(ref query, CheckStationaryTarget, bounds, true);

            // A partial search could hide a second hit. Discard the whole pass.
            if (query.Remaining < 0)
                return false;
        }

        return true;
    }

    private bool FindGridContacts(int count, ref PredictionQuery query, ReadOnlySpan<IslandData> islands,
        Vector2[] moves, float[] angles)
    {
        var low = new Vector2(float.PositiveInfinity);
        var high = new Vector2(float.NegativeInfinity);
        var grids = new GridQuery { Grids = _predictionGrids };
        for (var i = 0; i < count; i++)
        {
            ref readonly var move = ref _predictedMoves[i];
            if (move.Hits != 0 || move.Box.Parent != move.Box.Proxy.Xform.MapUid)
                continue;

            if (grids.Map == default)
                grids.Map = move.Box.Parent;
            if (grids.Map != move.Box.Parent)
                return true;

            var end = move.Box.Center + move.Delta;
            low = Vector2.Min(low, Vector2.Min(move.Box.Center, end) - move.Box.Half);
            high = Vector2.Max(high, Vector2.Max(move.Box.Center, end) + move.Box.Half);
        }

        if (grids.Map == default || !XformQuery.TryComp(grids.Map, out var map))
            return true;

        // Only consider nearby grids. If the set is crowded, retain the
        // ordinary predictions without choosing an arbitrary subset of grids.
        var margin = new Vector2(0.5f);
        try
        {
            _broadphase.GetBroadphases(map.MapID, new Box2(low - margin, high + margin), ref grids,
                static (Entity<BroadphaseComponent> grid, ref GridQuery state) =>
                {
                    if (grid.Owner != state.Map && state.Count < state.Grids.Length)
                        state.Grids[state.Count++] = grid;
                });

            if (grids.Count == PredictionGridLimit)
                return true;

            for (var i = 0; i < grids.Count; i++)
            {
                var grid = grids.Grids[i];
                if (!XformQuery.TryComp(grid.Owner, out var transform) || transform.ParentUid != grids.Map)
                    continue;

                var start = transform.LocalPosition;
                var angle = (float) transform.LocalRotation.Theta;
                var end = start;
                var heading = angle;
                var index = FindSolvedBody(grid.Owner, islands);
                if (index >= 0)
                {
                    end += moves[index];
                    heading += angles[index];
                }

                // Linear interpolation is only suitable for a small turn per step.
                if (MathF.Abs(heading - angle) > 0.1f)
                    continue;

                var initial = Matrix3x2.CreateRotation(-angle);
                var final = Matrix3x2.CreateRotation(-heading);
                var inverse = Matrix3x2.CreateRotation(heading);
                for (var j = 0; j < count; j++)
                {
                    ref var move = ref _predictedMoves[j];
                    // Also visit the remaining grids after a grid hit. Two
                    // overlapping decks must not select a winner by query order.
                    if (move.Box.Parent != grids.Map || move.Hits > 1 ||
                        move.Hits == 1 && move.Target.Parent == grids.Map)
                        continue;

                    var box = move.Box;
                    var center = Vector2.TransformNormal(box.Center - start, initial);
                    var last = Vector2.TransformNormal(box.Center + move.Delta - end, final);
                    var half = Vector2.Abs(Vector2.TransformNormal(new Vector2(box.Half.X, 0), final)) +
                               Vector2.Abs(Vector2.TransformNormal(new Vector2(0, box.Half.Y), final));
                    query.GridBox = new PredictionBox(box.Proxy, grid.Owner, center, half);
                    query.GridTravel = last - center;
                    query.Index = j;
                    var limit = center + PredictionHorizon * query.GridTravel;
                    var bounds = new Box2(Vector2.Min(center, limit) - half, Vector2.Max(center, limit) + half);
                    grid.Comp.StaticTree.QueryAabb(ref query, CheckGridTarget, bounds, true);
                    if (query.Remaining < 0)
                        return false;

                    if (move.Hits == 1 && move.Target.Parent == grid.Owner && move.Fraction < 1)
                    {
                        var local = center + move.Fraction * query.GridTravel;
                        move.GridDelta = end + Vector2.TransformNormal(local, inverse) - box.Center;
                    }
                }
            }

            return true;
        }
        finally
        {
            Array.Clear(_predictionGrids);
        }
    }

    private static bool CheckGridTarget(ref PredictionQuery query, in FixtureProxy proxy)
    {
        if (--query.Remaining < 0)
            return false;

        ref var move = ref query.Moves[query.Index];
        if (proxy.Body.BodyType != BodyType.Static || !proxy.Body.CanCollide ||
            proxy.Xform.ParentUid != query.GridBox.Parent ||
            !ShouldCollide(move.Box.Proxy.Fixture, proxy.Fixture) ||
            !TryPredictionBox(proxy, out var target) ||
            !TryPredictImpact(query.GridBox, target, query.GridTravel, out var fraction, true))
            return true;

        move.Hits++;
        move.Target = target;
        move.Fraction = fraction;
        return move.Hits < 2;
    }

    private static bool CheckStationaryTarget(ref PredictionQuery query, in FixtureProxy proxy)
    {
        if (--query.Remaining < 0)
            return false;

        ref var move = ref query.Moves[query.Index];
        var body = proxy.Body;
        if (proxy.Entity == move.Box.Proxy.Entity || !body.CanCollide ||
            proxy.Xform.ParentUid != move.Box.Parent ||
            body.BodyType != BodyType.Static && (body.BodyType != BodyType.Dynamic ||
                body.LinearVelocity != Vector2.Zero || body.AngularVelocity != 0) ||
            !ShouldCollide(move.Box.Proxy.Fixture, proxy.Fixture) ||
            !TryPredictionBox(proxy, out var target) ||
            !TryPredictImpact(move.Box, target, move.Delta, out var fraction))
            return true;

        move.Hits++;
        move.Target = target;
        move.Fraction = fraction;
        move.Partner = -1;
        return true;
    }

    // Sweep the relative centre through the Minkowski sum of two axis-aligned boxes.
    // Count near-future competitors but only correct crossings within the current step.
    private static bool TryPredictImpact(in PredictionBox a, in PredictionBox b, Vector2 delta, out float fraction,
        bool enteringGrid = false)
    {
        fraction = 1;
        var gap = b.Center - a.Center;
        var half = a.Half + b.Half;
        var enter = 0f;
        var exit = PredictionHorizon;
        if (!Clip(gap.X, half.X, delta.X, ref enter, ref exit))
            return false;

        var enterX = enter;
        if (!Clip(gap.Y, half.Y, delta.Y, ref enter, ref exit) || enter <= 0)
            return false;

        if (enter >= 1)
            return true;

        // Leave front-face overlaps to the normal solver. On a rotating deck
        // tangential travel can hide a deep entry, so also test the entry normal.
        if (exit >= 1 && Vector2.Dot(gap - delta, delta) >= 0)
        {
            if (!enteringGrid)
                return true;

            var x = enter == enterX;
            var step = x ? delta.X : delta.Y;
            var remaining = (x ? gap.X : gap.Y) - step;
            if (remaining * MathF.Sign(step) > GridDepthFraction * (x ? half.X : half.Y))
                return true;
        }

        fraction = MathF.Min(1, enter + PredictionOverlap / delta.Length());

        return true;

        static bool Clip(float gap, float half, float travel, ref float enter, ref float exit)
        {
            if (travel == 0)
                return MathF.Abs(gap) < half;

            var t1 = (gap - half) / travel;
            var t2 = (gap + half) / travel;
            enter = MathF.Max(enter, MathF.Min(t1, t2));
            exit = MathF.Min(exit, MathF.Max(t1, t2));
            return enter < exit;
        }
    }

    private bool ApplyPredictedContacts(int count, Span<IslandData> islands, Vector2[] moves, float[] angles,
        EntityLookupSystem.PreparedFixtureMove[]? prepared)
    {
        var budget = PredictionCorrectionBudget;
        for (var i = 0; i < count && budget > 0; i++)
        {
            ref var a = ref _predictedMoves[i];
            if (a.Hits != 1 || a.Fraction >= 1)
                continue;

            if (a.Partner < 0)
            {
                if (HasCompetingMove(i, count) || !IsStill(a.Target.Proxy, islands, moves, angles) ||
                    !CanPredictContact(a.Box, a.Target))
                    continue;

                moves[a.Index] = a.Target.Parent == a.Box.Parent ? a.Delta * a.Fraction : a.GridDelta;
            }
            else
            {
                ref var b = ref _predictedMoves[a.Partner];
                if (a.Partner < i || b.Partner != i || b.Hits != 1 || !CanPredictContact(a.Box, b.Box))
                    continue;

                // Keep the mass-weighted displacement, shortening only relative travel.
                var massA = a.Box.Proxy.Body.Mass;
                var massB = b.Box.Proxy.Body.Mass;
                if (massA <= 0 || massB <= 0 || !float.IsFinite(massA + massB))
                    continue;

                var correction = (a.Delta - b.Delta) * ((1 - a.Fraction) / (massA + massB));
                moves[a.Index] -= correction * massB;
                moves[b.Index] += correction * massA;
                if (prepared != null)
                    prepared[b.Index] = default;
            }

            if (prepared != null)
                prepared[a.Index] = default;
            budget--;
        }

        return budget != PredictionCorrectionBudget;
    }

    private bool HasCompetingMove(int index, int count)
    {
        var target = _predictedMoves[index].Target.Proxy.Entity;
        for (var j = 0; j < count; j++)
        {
            ref var other = ref _predictedMoves[j];
            if (j != index && other.Hits > 0 && other.Target.Proxy.Entity == target)
                return true;
        }

        return false;
    }

    private bool IsStill(FixtureProxy target, Span<IslandData> islands, Vector2[] moves, float[] angles)
    {
        if (target.Body.BodyType == BodyType.Static || !target.Body.Awake)
            return true;

        // An initially stationary dynamic body can have moved during this solve.
        var index = FindSolvedBody(target.Entity, islands);
        return index >= 0
            ? moves[index] == Vector2.Zero && angles[index] == 0
            : _omittedIdleBodies.Contains(target.Entity);
    }

    private static int FindSolvedBody(EntityUid uid, ReadOnlySpan<IslandData> islands)
    {
        foreach (ref readonly var island in islands)
        {
            for (var i = 0; i < island.Bodies.Count; i++)
            {
                if (island.Bodies[i].Owner == uid && island.Bodies[i].Comp1.BodyType != BodyType.Static)
                    return island.Offset + i;
            }
        }

        return -1;
    }

    private bool CanPredictContact(in PredictionBox a, in PredictionBox b)
    {
        var first = a.Proxy;
        var second = b.Proxy;
        // The narrow path only admits dynamic vs dynamic/static pairs. Custom
        // filters can mutate the world or consume randomness, so let the ordinary
        // contact pipeline handle both the decision and the movement in that case.
        return EntityManager.EventBus is EntityEventBus bus &&
               !bus.HasLocalHandlers<PreventCollideEvent>(first.Entity) &&
               !bus.HasLocalHandlers<PreventCollideEvent>(second.Entity) &&
               ShouldCollideJoints(first.Entity, second.Entity) &&
               IsCurrentContactFixture((first.Entity, first.Body, first.Xform), first.FixtureId,
                   first.Fixture, first.ChildIndex, first) &&
               IsCurrentContactFixture((second.Entity, second.Body, second.Xform), second.FixtureId,
                   second.Fixture, second.ChildIndex, second);
    }
}
