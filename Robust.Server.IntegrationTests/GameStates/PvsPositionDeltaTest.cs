using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using Moq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture, NonParallelizable]
public sealed class PvsPositionDeltaTest : RobustIntegrationTest
{
    [Test]
    public void IsolatedFullStateDoesNotEnableTheIndexForLightSessions()
    {
        var viewers = Enumerable.Range(0, 95)
            .Select(_ => new PvsSession(Mock.Of<ICommonSession>(), null!)).ToArray();
        foreach (var viewer in viewers)
            viewer.Budget.DirtyCount = PvsSystem.LargeStateEntityCount - 1;
        viewers[0].Budget.DirtyCount = 5000;
        Assert.That(PvsSystem.HasLargeDeltas(viewers), Is.False);
        for (var i = 1; i < 4; i++)
            viewers[i].Budget.DirtyCount = PvsSystem.LargeStateEntityCount;
        Assert.That(PvsSystem.HasLargeDeltas(viewers), Is.True);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    [TestCase(false, false, true, true, false)]
    [TestCase(false, false, true, true, true)]
    public async Task OnlyEquivalentPositionDeltasCanShareAFrame(bool global, bool diagnostics, bool moving = false,
        bool splitAck = false, bool oldestFirst = false)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid uid = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(Robust.Shared.CVars.NetPVS, true);
            var map = server.System<SharedMapSystem>().CreateMap();
            uid = server.EntMan.SpawnAttachedTo(null, new EntityCoordinates(map, Vector2.Zero));
            if (moving)
            {
                server.EntMan.AddComponent<PhysicsComponent>(uid);
                server.System<SharedPhysicsSystem>().SetBodyType(uid, BodyType.Dynamic);
            }
            if (global)
                server.System<PvsOverrideSystem>().AddGlobalOverride(uid);
            else
                server.EntMan.AddComponent<EyeComponent>(uid);
        });
        await RunTicksSync(server, client, 5);
        await server.WaitPost(() =>
        {
            if (splitAck)
                Assert.That(server.System<SharedPhysicsSystem>().SetLinearVelocity(uid, new Vector2(3, -2), wakeBody: false), Is.True);
            else
                server.System<SharedTransformSystem>().SetLocalRotation(uid, new Angle(0.5));
        });
        await RunTicksSync(server, client, 3);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var meta = server.EntMan.GetComponent<MetaDataComponent>(uid);
            var transform = server.EntMan.GetComponent<TransformComponent>(uid);
            var transforms = server.System<SharedTransformSystem>();
            var serializer = server.ResolveDependency<IRobustSerializer>();
            var now = server.Timing.CurTick;
            var baseline = oldestFirst ? now - 4 : now - 1;
            var otherBaseline = oldestFirst ? now - 1 : now - 4;
            var first = new PvsSession(server.PlayerMan.Sessions.Single(), null!);
            var second = new PvsSession(Mock.Of<ICommonSession>(), null!);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var payloads = (PvsMovementPayload) typeof(PvsSystem).GetField("_movementPayloads", flags)!.GetValue(pvs)!;
            var method = typeof(PvsSystem).GetMethod("GetPositionDelta", flags)!;
            var slots = (System.Collections.IDictionary) typeof(PvsSystem)
                .GetField("_positionDeltas", flags)!.GetValue(pvs)!;
            void Invoke(string name, params object[] args) =>
                typeof(PvsSystem).GetMethod(name, flags)!.Invoke(pvs, args);
            EntityState Build(PvsSession receiver, GameTick from)
            {
                var state = (EntityState) method.Invoke(pvs, [receiver, uid, meta, from])!;
                receiver.States.Add(state);
                return state;
            }
            byte[] Bytes(EntityState state)
            {
                using var buffer = new MemoryStream();
                serializer.SerializeDirect(buffer, new GameState(baseline, now, 0, new[] { state },
                    Array.Empty<SessionState>(), Array.Empty<NetEntity>()));
                return buffer.ToArray();
            }

            var detail = typeof(PvsSystem).GetField("_detailPvs", flags)!;
            byte[] Buffered(EntityState state)
            {
                using var output = new MemoryStream();
                using var buffer = PvsWriteBuffer.Rent(output);
                Assert.That(buffer.MovementPayload, Is.Null);
                buffer.MovementPayload = payloads;
                serializer.SerializeDirect(buffer, new GameState(baseline, now, 0, new[] { state },
                    Array.Empty<SessionState>(), Array.Empty<NetEntity>()));
                buffer.Flush();
                return output.ToArray();
            }
            var sample = typeof(PvsSystem).GetField("_componentSampleSession", flags)!;
            var previousDetail = detail.GetValue(pvs);
            var previousSample = sample.GetValue(pvs);
            try
            {
                detail.SetValue(pvs, diagnostics);
                first.Timing.Detailed = diagnostics;
                second.Timing.Detailed = diagnostics;
                transforms.SetLocalPosition(uid, new Vector2(5, 6));
                if (moving && !splitAck)
                {
                    Assert.That(server.System<SharedPhysicsSystem>().SetLinearVelocity(uid, new Vector2(3, -2), wakeBody: false), Is.True);
                }
                typeof(PvsSystem).GetField("_candidateTick", flags)!.SetValue(pvs, now);
                typeof(PvsSystem).GetField("_candidateFromTick", flags)!.SetValue(pvs, now - 5);
                if (global)
                    Invoke("CacheGlobalOverrides");
                else
                    Invoke("PrepareCandidate", new PvsChunk.ChunkEntity(uid, meta), 100);
                if (diagnostics)
                {
                    sample.SetValue(pvs, 0);
                    Invoke("PreparePositionDeltas");
                    Assert.That(slots.Contains(uid), Is.False);
                }
                sample.SetValue(pvs, -2);
                var uncached = splitAck ? Bytes(Build(second, otherBaseline)) : null;
                pvs.ClearSessionState(second);
                Invoke("PreparePositionDeltas");
                Assert.That(slots.Contains(uid), Is.True);
                var original = Build(first, baseline);
                Assert.That(first.Timing.TransformStates, Is.EqualTo(diagnostics ? 1 : 0));
                var bytes = Bytes(original);
                Assert.That(original.ComponentChanges.Value, Is.InstanceOf<List<ComponentChange>>());
                pvs.ClearSessionState(first);
                var shared = Build(second, baseline);
                Assert.That(shared, Is.Not.SameAs(original));
                Assert.That(shared.ComponentChanges.Value, Is.InstanceOf<ComponentChange[]>());
                Assert.That(Bytes(shared), Is.EqualTo(bytes));
                Assert.That(payloads.HasPayload(shared), Is.False);
                Assert.That(Buffered(shared), Is.EqualTo(bytes));
                Assert.That(payloads.HasPayload(shared), Is.True);
                Assert.That(Buffered(shared), Is.EqualTo(bytes));

                var frame = new PvsMovementPayload();
                var list = shared.ComponentChanges.Value.ToList();
                var entry = frame.Publish(meta, baseline, list);
                list.Clear();
                Assert.That(entry, Is.Not.Null);
                Assert.That(frame.ForBaseline(meta, baseline), Is.SameAs(entry));
                Assert.That(Bytes(entry!), Is.EqualTo(bytes));
                Assert.That(frame.ForBaseline(meta, otherBaseline), Is.Null);
                Assert.That(frame.Publish(meta, otherBaseline, list), Is.Null);
                frame.Clear();
                Assert.That(frame.ForBaseline(meta, baseline), Is.Null);

                var seen = new PvsData { LastSeen = now - 1, EntityLastAcked = baseline };
                second.FromTick = baseline;
                Assert.That(PvsSystem.IsContinuouslyVisible(in seen, baseline, now - 1, false), Is.True);
                Assert.That(PvsSystem.IsContinuouslyVisible(in seen, baseline, now - 1, true), Is.False);
                Assert.That(PvsSystem.IsContinuouslyVisible(in seen, baseline, now - 2, false), Is.False);
                Assert.That(PvsSystem.IsContinuouslyVisible(in seen, otherBaseline, now - 1, false), Is.False);
                seen.LastLeftView = baseline;
                Assert.That(PvsSystem.IsContinuouslyVisible(in seen, baseline, now - 1, false), Is.False);
                seen.LastLeftView = GameTick.Zero;
                Assert.That(pvs.GetVisibleMovement(second, uid, meta, in seen), Is.SameAs(shared));
                second.Budget.EntryBytesExhausted = true;
                Assert.That(pvs.GetVisibleMovement(second, uid, meta, in seen), Is.Null);
                second.Budget.EntryBytesExhausted = false;
                second.Grids.Deferred = 1;
                Assert.That(pvs.GetVisibleMovement(second, uid, meta, in seen), Is.Null);
                second.Grids.Deferred = 0;
                second.PendingUpdates.Add(default, default);
                Assert.That(pvs.GetVisibleMovement(second, uid, meta, in seen), Is.Null);
                second.PendingUpdates.Clear();
                if (splitAck)
                {
                    second.FromTick = otherBaseline;
                    Assert.That(pvs.GetVisibleMovement(second, uid, meta, in seen), Is.Null);
                    second.FromTick = baseline;
                }
                var collision = new EntityState(new NetEntity(shared.NetEntity.Id + 8192),
                    shared.ComponentChanges, shared.EntityLastModified);
                payloads.Register(collision);
                Assert.That(Buffered(collision), Is.EqualTo(Bytes(collision)));
                Assert.That(payloads.HasPayload(collision), Is.False);
                var many = Enumerable.Repeat(shared.ComponentChanges.Value.First(), 12).ToList();
                var large = payloads.Share(new NetEntity(shared.NetEntity.Id + 1), now, many)!;
                Assert.That(payloads.Share(large.NetEntity, now, many), Is.SameAs(large));
                Assert.That(payloads.Share(large.NetEntity, now - 1, many), Is.Null);
                Assert.That(payloads.Share(large.NetEntity, now, many.Skip(1).ToList()), Is.Null);
                Assert.That(Buffered(large), Is.EqualTo(Bytes(large)));
                Assert.That(payloads.HasPayload(large), Is.True);
                Assert.That(Buffered(large), Is.EqualTo(Bytes(large)));
                pvs.ClearSessionState(second);

                if (splitAck)
                {
                    // Скорость менялась раньше координат. Проверяем оба порядка прихода ACK.
                    Assert.That(shared.ComponentChanges.Value.Count(), Is.EqualTo(oldestFirst ? 2 : 1));
                    var other = Build(first, otherBaseline);
                    Assert.That(other.ComponentChanges.Value.Count(), Is.EqualTo(oldestFirst ? 1 : 2));
                    Assert.That(Bytes(other), Is.EqualTo(uncached));
                    Assert.That(Buffered(other), Is.EqualTo(uncached));
                    Assert.That(Build(second, baseline), Is.SameAs(shared));
                    return;
                }

                if (moving)
                {
                    var body = server.EntMan.GetComponent<PhysicsComponent>(uid);
                    Assert.That(shared.ComponentChanges.Value.Count(), Is.EqualTo(2));
                    server.System<SharedPhysicsSystem>().SetLinearVelocity(uid, new Vector2(4, -2), wakeBody: false);
                    Assert.That(Build(first, baseline), Is.Not.SameAs(shared));
                    server.System<SharedPhysicsSystem>().SetLinearVelocity(uid, new Vector2(3, -2), wakeBody: false);
                    Assert.That(Build(first, baseline), Is.SameAs(shared));
                    server.EntMan.DirtyField(uid, body, nameof(PhysicsComponent.AngularVelocity));
                    Assert.That(Build(first, baseline), Is.Not.SameAs(shared));
                    return;
                }

                // An older ACK needs rotation too. An initial state cannot be a delta.
                var late = Build(first, now - 4);
                Assert.That(late, Is.Not.SameAs(shared));
                var delta = (TransformComponentDeltaState) late.ComponentChanges.Value.Single().State!;
                Assert.That(delta.ChangedFields, Is.EqualTo(3UL));
                var initial = Build(second, GameTick.Zero);
                Assert.That(initial.ComponentChanges.Value.Any(c => c.State is TransformComponentState), Is.True);

                transforms.SetLocalPosition(uid, new Vector2(-4, 9));
                Assert.That(Build(first, baseline), Is.Not.SameAs(shared));
                transforms.SetLocalPosition(uid, new Vector2(5, 6));
                Assert.That(Build(first, baseline), Is.SameAs(shared));
                if (global)
                {
                    server.EntMan.AddComponent<EyeComponent>(uid);
                    Assert.That(Build(second, baseline), Is.Not.SameAs(shared));
                    server.EntMan.RemoveComponent<EyeComponent>(uid);
                    Assert.That(Build(second, baseline).NetComponents, Is.Not.Null);
                }

                transforms.SetLocalRotation(uid, new Angle(1.0));
                Assert.That(Build(first, baseline), Is.Not.SameAs(shared));
                Assert.That(transform.LastModifiedTick, Is.EqualTo(now));

                server.System<MetaDataSystem>().SetEntityName(uid, "second update");
                var renamed = Build(second, baseline);
                Assert.That(renamed.ComponentChanges.Value.Any(c => c.State is MetaDataComponentState), Is.True);
            }
            finally
            {
                detail.SetValue(pvs, previousDetail);
                sample.SetValue(pvs, previousSample);
                pvs.ClearSessionState(first);
                pvs.ClearSessionState(second);
                slots.Clear();
                payloads.Clear();
                Invoke("ClearComponentCandidates");
            }
        });
    }
}
