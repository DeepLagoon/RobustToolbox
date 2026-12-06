using System;
using System.Collections.Generic;
using Robust.Shared.GameObjects;
using Robust.Shared.Physics.Dynamics.Joints;

namespace Robust.Shared.Physics.Systems;

public abstract partial class SharedJointSystem
{
    /// <summary>Rebuild native constraints only inside a validated closed graph after all its bodies change maps.</summary>
    public void RestoreClosedGraphJoints(IEnumerable<JointState> states, IReadOnlySet<EntityUid> graph)
    {
        foreach (var state in states)
        {
            if (!TryGetEntity(state.UidA, out var a) || a is not { } bodyA || !graph.Contains(bodyA) ||
                !TryGetEntity(state.UidB, out var b) || b is not { } bodyB || !graph.Contains(bodyB) ||
                Transform(bodyA).MapUid != Transform(bodyB).MapUid)
                throw new InvalidOperationException("Joint transfer must remain inside one closed map graph.");
            if (TryComp<JointComponent>(bodyA, out var existing) && existing.GetJoints.ContainsKey(state.ID)) continue;
            AddJoint(state.GetJoint(EntityManager, bodyA));
        }
    }
}
