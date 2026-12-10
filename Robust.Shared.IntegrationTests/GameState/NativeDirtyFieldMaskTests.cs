using System;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Linq;
using System.Runtime.Intrinsics;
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
    [TestCase(5, 0)]
    [TestCase(5, 1)]
    [TestCase(5, 2)]
    [TestCase(5, 3)]
    [TestCase(12, 0)]
    [TestCase(12, 1)]
    [TestCase(12, 2)]
    [TestCase(12, 3)]
    public void ClassifiedMaskCpuProbe(int fields, int pattern)
    {
        var random = new Random(4217);
        var components = Enumerable.Range(0, 256).Select(_ => new PhysicsComponent
        {
            LastModifiedFields = Enumerable.Range(0, fields).Select(i => new GameTick(pattern switch
            {
                0 => 96u,
                1 => i == fields - 1 ? 104u : 96u,
                2 => 104u,
                _ => (uint)random.Next(96, 105)
            })).ToArray(),
        }).ToArray();
        ulong checksum = 0;
        (double Ms, ulong Sum) Measure(bool vector)
        {
            var start = Stopwatch.GetTimestamp();
            ulong sum = 0;
            for (var n = 0; n < 128; n++)
                foreach (var component in components)
                    sum += vector ? VectorMask(component, new GameTick(100)) : ScalarMask(component, new GameTick(100));
            return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, sum);
        }
        Measure(false); Measure(true);
        var scalar = new double[7]; var vector = new double[7];
        for (var i = 0; i < 7; i++)
        {
            var a = Measure(false); var b = Measure(true);
            Assert.That(b.Sum, Is.EqualTo(a.Sum)); checksum ^= a.Sum;
            scalar[i] = a.Ms; vector[i] = b.Ms;
        }
        Array.Sort(scalar); Array.Sort(vector);
        TestContext.Out.WriteLine($"Mask CPU probe: fields={fields}; pattern={pattern}; calls=32768; scalar_ms={scalar[3]:F4}; vector_ms={vector[3]:F4}; hardware={Vector128.IsHardwareAccelerated}; checksum={checksum}");
    }

    [Test]
    public void VectorMaskMatchesScalarAtAllLengthsAndUnsignedTickBoundaries()
    {
        var random = new Random(71);
        foreach (var length in Enumerable.Range(0, 65))
        foreach (var baseline in new uint[] { 0, 1, 100, int.MaxValue, (uint)int.MaxValue + 1, uint.MaxValue - 1, uint.MaxValue })
        {
            var component = new PhysicsComponent { LastModifiedFields = new GameTick[length] };
            for (var n = 0; n < length; n++)
                component.LastModifiedFields[n] = new GameTick(n % 3 == 0 ? baseline : (uint)random.NextInt64(0, (long)uint.MaxValue + 1));
            var from = new GameTick(baseline);
            Assert.That(VectorMask(component, from), Is.EqualTo(ScalarMask(component, from)), $"length={length}; from={baseline}");
            component.LastUnclassifiedDirty = GameTick.MaxValue;
            Assert.That(VectorMask(component, from), Is.EqualTo(ScalarMask(component, from)));
        }
    }

    private static ulong ScalarMask(IComponentDelta delta, GameTick from)
    {
        if (delta.LastUnclassifiedDirty > from) return ulong.MaxValue;
        ulong fields = 0;
        var modified = delta.LastModifiedFields;
        for (var i = 0; i < modified.Length; i++)
            if (modified[i] > from) fields |= 1UL << i;
        return fields;
    }

    private static ulong VectorMask(IComponentDelta delta, GameTick from)
        => EntityManager.GetModifiedAspects(delta, from);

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
