using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics.Dynamics;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedPhysicsSystem
{
    private const int RowIdleMinimum = 256;
    private const int RowBodyLimit = 300;
    private const int MovingRowBodyLimit = 1024;
    private const int MovingRowIslandLimit = 192;
    private const float MovingRowMinPeak = 0.17f;
    private const float FixtureRefitMaxDelta = 0.35f;
    private const int RowIslandLimit = 128;
    private const int RowLengthLimit = 32;
    private const int RowComparisonLimit = 4096;
    private const int RowBucketCount = 256;
    private const float RowWidth = 0.25f;

    private readonly List<EntityUid> _omittedIdleBodies = new();
    private readonly RowMember[] _rowMembers = new RowMember[MovingRowBodyLimit];

    private struct RowMember
    {
        public PredictionBox Box;
        public float Along;
        public float Across;
        public float HalfLength;
        public float HalfWidth;
        public float Travel;
        public float Mass;
        public float Offset;
        public float Lane;
        public bool Vertical;
        public int Index;
        public int Next;
    }

    private struct RowBlock
    {
        public int First;
        public float Weight;
        public float Mean;
    }

    [Flags]
    private enum RowAxes : byte
    {
        None = 0,
        X = 1,
        Y = 2,
        Both = X | Y
    }

    // Only collect rows on axes with opposing movement and at least one large
    // displacement. Otherwise unrelated traffic can exhaust the comparison budget.
    private static RowAxes FindMovingAxes(ReadOnlySpan<IslandData> islands, Vector2[] moves)
    {
        var min = Vector2.Zero;
        var max = Vector2.Zero;
        foreach (ref readonly var island in islands)
        {
            if (island.Joints.Count != 0)
                continue;

            for (var i = 0; i < island.Bodies.Count; i++)
            {
                // A static entry stores its world position, not a displacement.
                if (island.Bodies[i].Comp1.BodyType == BodyType.Static)
                    continue;

                var delta = moves[island.Offset + i];
                min = Vector2.Min(min, delta);
                max = Vector2.Max(max, delta);
            }
        }

        var axes = RowAxes.None;
        if (min.X < -PredictionMinTravel && max.X > PredictionMinTravel &&
            MathF.Max(-min.X, max.X) > MovingRowMinPeak)
            axes |= RowAxes.X;
        if (min.Y < -PredictionMinTravel && max.Y > PredictionMinTravel &&
            MathF.Max(-min.Y, max.Y) > MovingRowMinPeak)
            axes |= RowAxes.Y;

        return axes;
    }

    // Hash the transverse coordinate and keep each bucket sorted. Bound the
    // insertion work before writing any results, even for coincident rows.
    private int PredictContactRows(ReadOnlySpan<IslandData> islands, Vector2[] moves, float[] angles,
        EntityLookupSystem.PreparedFixtureMove[]? prepared, RowAxes axes, bool movingRows)
    {
        Span<int> heads = stackalloc int[RowBucketCount];
        heads.Fill(-1);
        var count = 0;
        var comparisons = 0;
        try
        {
            foreach (ref readonly var island in islands)
            {
                if (island.Joints.Count != 0)
                    continue;

                for (var i = 0; i < island.Bodies.Count; i++)
                {
                    var index = island.Offset + i;
                    var delta = moves[index];
                    if (angles[index] != 0 || (delta.X == 0) == (delta.Y == 0))
                        continue;

                    var vertical = delta.Y != 0;
                    if ((axes & (vertical ? RowAxes.Y : RowAxes.X)) == 0)
                        continue;

                    var ent = island.Bodies[i];
                    var body = ent.Comp1;
                    // Slow members can still belong to a chain already in contact.
                    if (movingRows && delta.LengthSquared() < PredictionMinTravel * PredictionMinTravel &&
                        body.ContactCount == 0)
                        continue;

                    if (body.BodyType != BodyType.Dynamic || !body.Hard || !body.CanCollide ||
                        body.Mass <= 0 || !float.IsFinite(body.Mass) ||
                        ent.Comp2.ParentUid != ent.Comp2.MapUid || _gridQuery.HasComp(ent.Owner) ||
                        !_fixturesQuery.TryComp(ent.Owner, out var fixtures) || fixtures.FixtureCount != 1)
                        continue;

                    var iter = fixtures.Fixtures.Values.GetEnumerator();
                    if (!iter.MoveNext() || iter.Current.ProxyCount != 1 ||
                        !TryPredictionBox(iter.Current.Proxies[0], out var box))
                        continue;

                    var along = vertical ? box.Center.Y : box.Center.X;
                    var across = vertical ? box.Center.X : box.Center.Y;
                    var lane = MathF.Round(across / RowWidth);
                    var travel = vertical ? delta.Y : delta.X;
                    if (!float.IsFinite(along) || !float.IsFinite(lane) || !float.IsFinite(travel))
                        continue;

                    var bucket = ((int) lane * 2 + (vertical ? 1 : 0)) & (RowBucketCount - 1);
                    ref var link = ref heads[bucket];
                    while (link >= 0)
                    {
                        if (++comparisons > RowComparisonLimit)
                            return 0;

                        ref var other = ref _rowMembers[link];
                        if (other.Lane > lane || other.Lane == lane && other.Along > along)
                            break;

                        link = ref other.Next;
                    }

                    _rowMembers[count] = new RowMember
                    {
                        Box = box,
                        Along = along,
                        Across = across,
                        Lane = lane,
                        Vertical = vertical,
                        HalfLength = vertical ? box.Half.Y : box.Half.X,
                        HalfWidth = vertical ? box.Half.X : box.Half.Y,
                        Travel = travel,
                        Mass = body.Mass,
                        Index = index,
                        Next = link,
                    };
                    link = count++;
                }
            }

            return count > PredictionLimit ? CorrectContactRows(heads, moves, prepared) : 0;
        }
        finally
        {
            // Each proxy holds references to ECS components.
            Array.Clear(_rowMembers, 0, count);
        }
    }

    private int CorrectContactRows(ReadOnlySpan<int> heads, Vector2[] moves,
        EntityLookupSystem.PreparedFixtureMove[]? prepared)
    {
        Span<int> row = stackalloc int[RowLengthLimit];
        Span<RowBlock> blocks = stackalloc RowBlock[RowLengthLimit];
        var corrected = 0;
        foreach (var head in heads)
        {
            var next = head;
            while (next >= 0)
            {
                var length = 0;
                var deep = false;
                var previous = next;
                while (next >= 0)
                {
                    ref readonly var member = ref _rowMembers[next];
                    if (length > 0)
                    {
                        ref readonly var last = ref _rowMembers[previous];
                        var half = (member.HalfLength + last.HalfLength) * 0.5f;
                        // Quantization alone is insufficient for narrow boxes.
                        if (last.Lane != member.Lane || last.Box.Parent != member.Box.Parent ||
                            member.Along - last.Along < half || half <= PredictionOverlap ||
                            MathF.Abs(member.Across - last.Across) > (member.HalfWidth + last.HalfWidth) * 0.5f ||
                            !ShouldCollide(last.Box.Proxy.Fixture, member.Box.Proxy.Fixture))
                            break;

                        deep |= member.Along - last.Along + member.Travel - last.Travel < half;
                    }

                    if (length < row.Length)
                        row[length] = next;

                    length++;
                    previous = next;
                    next = member.Next;
                }

                // Never resolve a truncated prefix of an overlong row.
                if (deep && length <= row.Length)
                    corrected += ProjectRow(row[..length], blocks, moves, prepared);
            }
        }

        return corrected;
    }

    // Subtract the required centre separations. The resulting coordinates
    // must be nondecreasing. Pool adjacent violators using mass as weight so
    // each merged block preserves the displacement of its centre of mass.
    private int ProjectRow(ReadOnlySpan<int> row, Span<RowBlock> blocks, Vector2[] moves,
        EntityLookupSystem.PreparedFixtureMove[]? prepared)
    {
        var count = 0;
        var offset = 0f;
        var origin = _rowMembers[row[0]].Along;
        for (var i = 0; i < row.Length; i++)
        {
            ref var member = ref _rowMembers[row[i]];
            if (i > 0)
                offset += member.HalfLength + _rowMembers[row[i - 1]].HalfLength - PredictionOverlap;

            member.Offset = offset;
            var block = new RowBlock
            {
                First = i,
                Weight = member.Mass,
                Mean = member.Along - origin + member.Travel - offset,
            };

            while (count > 0 && blocks[count - 1].Mean > block.Mean)
            {
                var left = blocks[--count];
                block.Weight += left.Weight;
                block.Mean += (left.Mean - block.Mean) * (left.Weight / block.Weight);
                block.First = left.First;
            }

            if (!float.IsFinite(block.Weight) || !float.IsFinite(block.Mean))
                return 0;

            blocks[count++] = block;
        }

        var corrected = 0;
        for (var j = 0; j < count; j++)
        {
            var block = blocks[j];
            var end = j + 1 == count ? row.Length : blocks[j + 1].First;
            if (end == block.First + 1)
                continue;

            // A joint or a gameplay filter rules out the entire coupled block.
            var eligible = true;
            for (var i = block.First + 1; i < end; i++)
            {
                if (!CanPredictContact(_rowMembers[row[i - 1]].Box, _rowMembers[row[i]].Box))
                {
                    eligible = false;
                    break;
                }
            }

            if (!eligible)
                continue;

            for (var i = block.First; i < end; i++)
            {
                ref readonly var member = ref _rowMembers[row[i]];
                var travel = block.Mean + member.Offset - (member.Along - origin);
                moves[member.Index] = member.Vertical ? new Vector2(0, travel) : new Vector2(travel, 0);
                if (prepared != null)
                    prepared[member.Index] = default;
                corrected++;
            }
        }

        return corrected;
    }
}
