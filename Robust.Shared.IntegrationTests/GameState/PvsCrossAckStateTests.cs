using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsCrossAckStateTests : RobustIntegrationTest
{
    [TestCase(4)]
    [TestCase(16)]
    [TestCase(64)]
    public async Task EquivalentNativeDeltasShareAcrossAcksButDifferentFieldMasksDoNot(int viewers)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(viewers);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(PvsCommonStateCVars.Enabled, true);
            var map = server.System<SharedMapSystem>().CreateMap();
            foreach (var session in sessions)
            {
                var viewer = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                server.PlayerMan.SetAttachedEntity(session, viewer);
                server.PlayerMan.JoinGame(session);
            }
            target = sessions[0].AttachedEntity!.Value;
            server.EntMan.AddComponent<PhysicsComponent>(target);
            server.System<SharedPhysicsSystem>().SetBodyType(target, BodyType.Kinematic);
            server.EntMan.AddComponent<CandidateOwnerComponent>(target);
            var recipient = server.EntMan.AddComponent<CandidateRecipientComponent>(target);
            recipient.Denied = sessions[3].Name;
        });
        await server.WaitRunTicks(30);
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            pvs.CacheSessionData(sessions);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            object? Call(string name, params object?[] args) => typeof(PvsSystem).GetMethod(name, flags)!.Invoke(pvs, args);
            var meta = em.GetComponent<MetaDataComponent>(target);
            var tick = server.ResolveDependency<IGameTiming>().CurTick;
            var xform = em.GetComponent<TransformComponent>(target);
            var body = em.GetComponent<PhysicsComponent>(target);
            xform.LastUnclassifiedDirty = body.LastUnclassifiedDirty = GameTick.Zero;
            Array.Fill(xform.LastModifiedFields, GameTick.Zero);
            Array.Fill(body.LastModifiedFields, GameTick.Zero);
            server.System<SharedTransformSystem>().SetLocalPosition(target, new Vector2(3, 5));
            em.DirtyField(target, body, nameof(PhysicsComponent.LinearVelocity));
            em.Dirty(target, em.GetComponent<CandidateOwnerComponent>(target));
            em.Dirty(target, em.GetComponent<CandidateRecipientComponent>(target));
            for (var i = 0; i < sessions.Length; i++) pvs.PlayerData[sessions[i]].LastReceivedAck = tick - (uint)(i % 4 + 1);
            var serializer = server.ResolveDependency<IRobustSerializer>();
            EntityState State(int i) => (EntityState)Call("GetEntityState", sessions[i], target, tick - (uint)(i % 4 + 1), meta, null)!;
            byte[] Bytes(EntityState state)
            {
                using var stream = new MemoryStream();
                serializer.SerializeDirect(stream, state);
                return stream.ToArray();
            }
            void Prepare() => Call("BeforeSerializeStates");
            byte[][] Reference()
            {
                Call("ClearComponentCandidates");
                return Enumerable.Range(0, viewers).Select(i =>
                {
                    var state = State(i);
                    try { return Bytes(state); }
                    finally { Call("ReturnEntityState", state); }
                }).ToArray();
            }
            var expected = Reference();
            Prepare();
            TransformComponentDeltaState? sharedTransform = null;
            PhysicsComponentDeltaState? sharedBody = null;
            for (var i = 0; i < viewers; i++)
            {
                var state = State(i);
                try
                {
                    Assert.That(Bytes(state), Is.EqualTo(expected[i]), "Each recipient must retain its exact reference payload.");
                    var transform = state.ComponentChanges!.Value.Select(c => c.State).OfType<TransformComponentDeltaState>().Single();
                    var physics = state.ComponentChanges.Value.Select(c => c.State).OfType<PhysicsComponentDeltaState>().Single();
                    if (i > 0) { Assert.That(transform, Is.SameAs(sharedTransform)); Assert.That(physics, Is.SameAs(sharedBody)); }
                    sharedTransform = transform; sharedBody = physics;
                }
                finally { Call("ReturnEntityState", state); }
            }
            (long Bytes, double Milliseconds) Allocated(bool sharing)
            {
                server.CfgMan.SetCVar(PvsCommonStateCVars.Enabled, sharing);
                var before = GC.GetAllocatedBytesForCurrentThread();
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                for (var n = 0; n < 128; n++)
                {
                    // Include per-frame cache preparation on both paths.
                    Prepare();
                    for (var i = 0; i < viewers; i++) Call("ReturnEntityState", State(i));
                }
                return (GC.GetAllocatedBytesForCurrentThread() - before,
                    System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            Allocated(false); Allocated(true);
            var referenceRuns = new List<(long Bytes, double Milliseconds)>();
            var sharedRuns = new List<(long Bytes, double Milliseconds)>();
            for (var pair = 0; pair < 7; pair++)
            {
                if ((pair & 1) == 0) { referenceRuns.Add(Allocated(false)); sharedRuns.Add(Allocated(true)); }
                else { sharedRuns.Add(Allocated(true)); referenceRuns.Add(Allocated(false)); }
            }
            var original = referenceRuns.OrderBy(run => run.Milliseconds).ElementAt(3);
            var common = sharedRuns.OrderBy(run => run.Milliseconds).ElementAt(3);
            TestContext.Out.WriteLine($"Cross-ACK native snapshots, 128 frames / {128 * viewers} recipient updates, {viewers} viewers, including preparation: " +
                $"reference={original.Bytes} bytes / {original.Milliseconds:F3} ms; shared={common.Bytes} bytes / {common.Milliseconds:F3} ms; median of 7 alternating pairs.");
            Assert.That(common.Bytes, Is.LessThan(original.Bytes));

            // Older clients also need rotation; the newer ACK already includes it.
            var rotationIndex = em.ComponentFactory.GetRegistration<TransformComponent>().NetworkedFieldLookup[nameof(TransformComponent.LocalRotation)];
            xform.LastModifiedFields[rotationIndex] = tick - 3;
            expected = Reference(); Prepare();
            var first = State(0); var last = State(3);
            try
            {
                Assert.That(Bytes(first), Is.EqualTo(expected[0])); Assert.That(Bytes(last), Is.EqualTo(expected[3]));
                Assert.That(first.ComponentChanges!.Value.Select(c => c.State).OfType<TransformComponentDeltaState>().Single(),
                    Is.Not.SameAs(last.ComponentChanges!.Value.Select(c => c.State).OfType<TransformComponentDeltaState>().Single()));
            }
            finally { Call("ReturnEntityState", first); Call("ReturnEntityState", last); Call("ClearComponentCandidates"); }
        });
    }
}
