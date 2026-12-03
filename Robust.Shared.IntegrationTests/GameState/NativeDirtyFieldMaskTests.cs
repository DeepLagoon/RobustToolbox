using System;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class NativeDirtyFieldMaskTests : RobustIntegrationTest
{
    [Test]
    public async Task NumericFieldsRetainSameTickMaskWideningWithoutUnclassifiedDirtiness()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        EntityUid uid = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            uid = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, System.Numerics.Vector2.Zero));
            server.EntMan.AddComponent<PhysicsComponent>(uid);
        });
        await server.WaitRunTicks(3);
        await server.WaitPost(() =>
        {
            var entities = (EntityManager)server.EntMan;
            var now = server.ResolveDependency<IGameTiming>().CurTick;
            var before = now - 1;
            var transform = entities.GetComponent<TransformComponent>(uid);
            var fields = entities.ComponentFactory.GetRegistration<TransformComponent>().NetworkedFieldLookup;
            Assert.That(fields[nameof(TransformComponent.LocalPosition)], Is.EqualTo(SharedTransformSystem.TransformLocalPositionIndex));
            Assert.That(fields[nameof(TransformComponent.LocalRotation)], Is.EqualTo(SharedTransformSystem.TransformLocalRotationIndex));
            Array.Fill(transform.LastModifiedFields, before);
            transform.LastUnclassifiedDirty = before;
            entities.DirtyFieldMask(uid, transform, 1UL << SharedTransformSystem.TransformLocalPositionIndex);
            entities.DirtyFieldMask(uid, transform, 1UL << SharedTransformSystem.TransformLocalRotationIndex);
            Assert.That(EntityManager.GetModifiedAspects(transform, before), Is.EqualTo(3UL));
            Assert.That(transform.LastUnclassifiedDirty, Is.EqualTo(before));

            var body = entities.GetComponent<PhysicsComponent>(uid);
            var physicsFields = entities.ComponentFactory.GetRegistration<PhysicsComponent>().NetworkedFieldLookup;
            Assert.That(physicsFields[nameof(PhysicsComponent.LinearVelocity)], Is.EqualTo(PhysicsComponentDeltaState.LinearVelocityIndex));
            Assert.That(physicsFields[nameof(PhysicsComponent.AngularVelocity)], Is.EqualTo(PhysicsComponentDeltaState.AngularVelocityIndex));
            Array.Fill(body.LastModifiedFields, before);
            body.LastUnclassifiedDirty = before;
            const ulong velocityFields = (1UL << PhysicsComponentDeltaState.LinearVelocityIndex)
                                       | (1UL << PhysicsComponentDeltaState.AngularVelocityIndex);
            entities.DirtyFieldMask(uid, body, velocityFields);
            Assert.That(EntityManager.GetModifiedAspects(body, before), Is.EqualTo(velocityFields));
            Assert.That(body.LastUnclassifiedDirty, Is.EqualTo(before));
        });
    }
}
