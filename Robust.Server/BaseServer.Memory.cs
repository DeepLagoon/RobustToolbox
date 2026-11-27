using Robust.Server.Diagnostics;
using Robust.Shared.Audio.Components;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Spawners;

namespace Robust.Server;

internal sealed partial class BaseServer
{
    private void CollectMemoryCounters(MemoryDiagnosticCounters counters)
    {
        counters.Add("ecs.entities", _entityManager.EntityCount);
        counters.Add("ecs.deletion_queue", ((EntityManager)_entityManager).QueuedDeletionCount);
        counters.Add("ecs.maps", _entityManager.Count<MapComponent>());
        counters.Add("ecs.grids", _entityManager.Count<MapGridComponent>());
        counters.Add("ecs.physics", _entityManager.Count<PhysicsComponent>());
        counters.Add("ecs.audio", _entityManager.Count<AudioComponent>());
        counters.Add("ecs.timed_despawn", _entityManager.Count<TimedDespawnComponent>());
        counters.Add("players.sessions", _playerManager.Sessions.Length);
    }
}
