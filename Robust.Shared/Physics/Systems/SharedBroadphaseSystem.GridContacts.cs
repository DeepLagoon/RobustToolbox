using System.Collections.Generic;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Physics.BroadPhase;
using Robust.Shared.Physics.Dynamics;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedBroadphaseSystem
{
    [Dependency] private INetManager _gridContactNetwork = default!;

    private const int SecondGridCandidateLimit = 1024;
    private readonly List<FixtureProxy> _secondGridProxies = new();
    private readonly List<EntityUid> _secondGridSundries = new();

    private void CollectAdjacentGridContacts(HashSet<EntityUid> movedGrids)
    {
        BroadphaseComponent? pending = null;
        var first = default(Box2);
        bool tryPairs = true;
        foreach (var uid in movedGrids)
        {
            var grid = _gridQuery.GetComponent(uid);
            var xform = _xformQuery.GetComponent(uid);
            if (!_broadphaseQuery.TryComp(xform.MapUid, out var map))
                continue;
            var bounds = _transform.GetWorldMatrix(xform).TransformBox(grid.LocalAABB);
            bounds = bounds.Enlarged(GetBroadphaseExpand(_physicsQuery.GetComponent(uid), _frameTime));

            if (pending != null)
            {
                if (tryPairs && pending == map && CloseBounds(first, bounds) &&
                    map.DynamicTree is DynamicTreeBroadPhase dynamicTree && map.StaticTree is DynamicTreeBroadPhase staticTree)
                {
                    if (CollectPair(map, dynamicTree, staticTree, first, bounds))
                    {
                        pending = null;
                        continue;
                    }
                    // Avoid retrying dense second-grid buffers for the rest of this pass.
                    tryPairs = false;
                }

                CollectSingle(pending, first);
            }
            pending = map;
            first = bounds;
        }

        if (pending != null)
            CollectSingle(pending, first);
    }

    private static bool CloseBounds(in Box2 a, in Box2 b)
    {
        var combined = a.Union(b);
        return combined.Width <= 1.25f * System.MathF.Min(a.Width, b.Width) &&
               combined.Height <= 1.25f * System.MathF.Min(a.Height, b.Height);
    }

    private void CollectSingle(BroadphaseComponent map, Box2 bounds)
    {
        var excluded = _physicsSystem.MoveBuffer;
        if (map.DynamicTree is DynamicTreeBroadPhase dynamicTree && map.StaticTree is DynamicTreeBroadPhase staticTree)
        {
            QuerySingle(dynamicTree.Tree, bounds, _gridMoveBuffer, excluded);
            QuerySingle(staticTree.Tree, bounds, _gridMoveBuffer, excluded);
        }
        else
        {
            var state = (excluded, _gridMoveBuffer);
            QueryMapBroadphase(map.DynamicTree, ref state, bounds);
            QueryMapBroadphase(map.StaticTree, ref state, bounds);
        }
        QuerySingle(map.SundriesTree._b2Tree, bounds, _gridSundriesMoveBuffer, null);
        QuerySingle(map.StaticSundriesTree._b2Tree, bounds, _gridSundriesMoveBuffer, null);
    }

    private static void QuerySingle<T>(B2DynamicTree<T> tree, Box2 bounds, HashSet<T> results, HashSet<T>? excluded) where T : notnull
    {
        if (tree.ProxyCount == 0)
            return;
        var state = (tree, results, excluded);
        tree.Query(ref state, static (ref (B2DynamicTree<T> Tree, HashSet<T> Results, HashSet<T>? Excluded) s, DynamicTree.Proxy id) =>
        {
            var value = s.Tree.GetUserData(id)!;
            if (s.Excluded?.Contains(value) != true)
                s.Results.Add(value);
            return true;
        }, bounds);
    }

    private bool CollectPair(BroadphaseComponent map, DynamicTreeBroadPhase dynamicTree, DynamicTreeBroadPhase staticTree,
        Box2 first, Box2 second)
    {
        // The union query walks leaves in the same DFS order as each individual
        // query. Insert first-grid hits immediately and hold only second-only hits
        // until all first-grid trees have been visited.

        var union = first.Union(second);
        try
        {
            bool complete =
                QueryPair(dynamicTree.Tree, first, second, union, _gridMoveBuffer, _secondGridProxies, _physicsSystem.MoveBuffer) &&
                QueryPair(staticTree.Tree, first, second, union, _gridMoveBuffer, _secondGridProxies, _physicsSystem.MoveBuffer) &&
                QueryPair(map.SundriesTree._b2Tree, first, second, union, _gridSundriesMoveBuffer, _secondGridSundries, null) &&
                QueryPair(map.StaticSundriesTree._b2Tree, first, second, union, _gridSundriesMoveBuffer, _secondGridSundries, null);
            if (complete)
            {
                foreach (var proxy in _secondGridProxies)
                    _gridMoveBuffer.Add(proxy);
                foreach (var uid in _secondGridSundries)
                    _gridSundriesMoveBuffer.Add(uid);
            }
            return complete;
        }
        finally
        {
            // On overflow, only a prefix of the first grid has been published.
            // Replaying the first grid restores its suffix in the original order.
            _secondGridProxies.Clear();
            _secondGridSundries.Clear();
        }
    }

    private static bool QueryPair<T>(B2DynamicTree<T> tree, Box2 first, Box2 second, Box2 union,
        HashSet<T> results, List<T> later, HashSet<T>? excluded) where T : notnull
    {
        if (tree.ProxyCount == 0)
            return true;
        var state = (tree, first, second, results, later, excluded, complete: true);
        tree.Query(ref state, static (ref (B2DynamicTree<T> Tree, Box2 First, Box2 Second,
            HashSet<T> Results, List<T> Later, HashSet<T>? Excluded, bool Complete) s, DynamicTree.Proxy id) =>
        {
            var bounds = s.Tree.GetFatAabb(id)!.Value;
            var value = s.Tree.GetUserData(id)!;
            if (s.Excluded?.Contains(value) == true)
                return true;
            if (bounds.Intersects(s.First))
                s.Results.Add(value);
            else if (bounds.Intersects(s.Second))
            {
                if (s.Later.Count == SecondGridCandidateLimit)
                {
                    s.Complete = false;
                    return false;
                }
                s.Later.Add(value);
            }
            return true;
        }, union);
        return state.complete;
    }
}
