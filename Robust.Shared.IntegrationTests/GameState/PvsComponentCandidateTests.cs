using System;
using System.Collections;
using System.Collections.Generic;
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
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsComponentCandidateTests : RobustIntegrationTest
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task FrameSnapshotDoesNotShareHiddenChanges(bool ownerFirst)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(2);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            target = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            server.PlayerMan.SetAttachedEntity(sessions[0], target);
            server.EntMan.AddComponent<CandidateOwnerComponent>(target);
            server.EntMan.AddComponent<CandidateRecipientComponent>(target).Denied = sessions[1].Name;
        });
        await server.WaitRunTicks(8);
        await server.WaitAssertion(() =>
        {
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            var meta = em.GetComponent<MetaDataComponent>(target);
            var now = server.Timing.CurTick;
            var baseline = now - 1;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var frame = typeof(PvsSystem).GetField("_frameSnapshots", flags)!;
            var payloads = (PvsMovementPayload)typeof(PvsSystem).GetField("_movementPayloads", flags)!.GetValue(pvs)!;
            var changed = typeof(PvsSystem).GetMethod("GetChangedEntityState", flags)!;
            EntityState Read(int viewer, GameTick from) =>
                (EntityState)changed.Invoke(pvs, [sessions[viewer], target, from, meta, null])!;
            var other = ownerFirst ? 1 : 0;
            server.System<SharedTransformSystem>().SetLocalPosition(target, new Vector2(3, 5));
            frame.SetValue(pvs, true);
            try
            {
                var motion = Read(1 - other, baseline);
                Assert.That(Read(other, baseline), Is.SameAs(motion));
                Assert.That(Read(other, now - 2), Is.Not.SameAs(motion));
                payloads.Clear();

                em.Dirty(target, em.GetComponent<CandidateOwnerComponent>(target));
                em.Dirty(target, em.GetComponent<CandidateRecipientComponent>(target));
                var first = Read(1 - other, baseline);
                var second = Read(other, baseline);
                Assert.That(second, Is.Not.SameAs(first));
                Assert.That(payloads.ForBaseline(meta, baseline), Is.Null);
                var owner = ownerFirst ? first : second;
                var guest = ownerFirst ? second : first;
                Assert.That(owner.ComponentChanges.Value.Count(c => c.State is CandidateState), Is.EqualTo(2));
                Assert.That(guest.ComponentChanges.Value.Any(c => c.State is CandidateState), Is.False);
            }
            finally
            {
                payloads.Clear();
                frame.SetValue(pvs, false);
            }
        });
    }

    [Test]
    public async Task OldAckScanOmitsOwnerOnlyChangesForOtherRecipients()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(2);
        EntityUid target = default;
        EntityUid map = default;
        EntityUid deferred = default;
        await server.WaitPost(() =>
        {
            server.System<PvsSystem>().ProcessDisconnections();
            map = server.System<SharedMapSystem>().CreateMap();
            target = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            deferred = server.EntMan.CreateEntityUninitialized(null, new EntityCoordinates(map, new Vector2(5, 6)));
            server.EntMan.AddComponent<CandidateOwnerComponent>(target);
            server.PlayerMan.SetAttachedEntity(sessions[0], target);
        });
        await server.WaitRunTicks(PvsSystem.DirtyBufferSize + 12);
        await server.WaitAssertion(() =>
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            var seen = (HashSet<ICommonSession>)typeof(PvsSystem).GetField("_seenAllEnts", flags)!.GetValue(pvs)!;
            var scan = typeof(PvsSystem).GetMethod("GetAllEntityStates", flags)!.CreateDelegate<Action<PvsSession>>(pvs);
            var release = typeof(PvsSystem).GetMethod("ReturnEntityState", flags)!.CreateDelegate<Action<EntityState>>(pvs);
            var baseline = server.ResolveDependency<IGameTiming>().CurTick - (PvsSystem.DirtyBufferSize + 1u);
            var existing = em.GetNetEntity(target);
            em.InitializeAndStartEntity(deferred);
            var deferredNet = em.GetNetEntity(deferred);
            var created = em.GetNetEntity(em.SpawnEntity(null, new EntityCoordinates(map, Vector2.One)));
            em.Dirty(target, em.GetComponent<CandidateOwnerComponent>(target));

            void Check(ICommonSession recipient, bool full, bool expectExisting)
            {
                seen.Add(recipient);
                var data = new PvsSession(recipient, null!) { FromTick = full ? GameTick.Zero : baseline, RequestedFull = full };
                try
                {
                    scan(data);
                    Assert.That(data.States.Any(s => s.NetEntity == created && !s.Empty), Is.True);
                    var initial = data.States.Single(s => s.NetEntity == deferredNet);
                    Assert.That(initial.ComponentChanges!.Value.Select(c => c.State).OfType<TransformComponentState>()
                        .Any(t => t.LocalPosition == new Vector2(5, 6)), Is.True,
                        "A deferred map allocation needs its pre-ACK transform when it first becomes visible.");
                    Assert.That(data.States.Any(s => s.NetEntity == existing), Is.EqualTo(expectExisting));
                    Assert.That(data.States.Any(s => s.Empty), Is.False);
                }
                finally
                {
                    foreach (var state in data.States)
                        release(state);
                }
            }

            Check(sessions[0], false, true);
            Check(sessions[1], false, false);
            Check(sessions[1], true, true);
        });
    }

    [Test]
    public async Task NativeComponentsCreatedAfterAckBuildTheirFullStateOnlyOnce()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(1);
        await server.WaitRunTicks(8);
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var map = server.System<SharedMapSystem>().CreateMap();
            var target = em.SpawnEntity(null, new EntityCoordinates(map, new Vector2(3, 5)));
            var body = em.AddComponent<PhysicsComponent>(target);
            var transform = em.GetComponent<TransformComponent>(target);
            var now = server.ResolveDependency<IGameTiming>().CurTick;
            // Force a field delta at a baseline preceding the new component, so the
            // previous path would construct that delta and immediately discard it.
            transform.LastUnclassifiedDirty = GameTick.Zero;
            body.LastUnclassifiedDirty = GameTick.Zero;
            em.DirtyField(target, transform, nameof(TransformComponent.LocalPosition));
            em.DirtyField(target, body, nameof(PhysicsComponent.LinearVelocity));
            var diagnostics = new PvsSession(sessions[0], null!);
            diagnostics.Timing.Detailed = true;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var state = (EntityState)typeof(PvsSystem).GetMethod("GetEntityState", flags)!
                .Invoke(pvs, [sessions[0], target, now - 1, em.GetComponent<MetaDataComponent>(target), diagnostics])!;
            try
            {
                Assert.That(diagnostics.Timing.TransformStates, Is.EqualTo(1));
                Assert.That(diagnostics.Timing.PhysicsStates, Is.EqualTo(1));
                var states = state.ComponentChanges!.Value.Select(c => c.State).ToArray();
                Assert.That(states.OfType<TransformComponentState>().Single().LocalPosition, Is.EqualTo(new Vector2(3, 5)));
                Assert.That(states.OfType<PhysicsComponentState>().Count(), Is.EqualTo(1));
                Assert.That(states.OfType<IComponentDeltaState>(), Is.Empty);
            }
            finally { typeof(PvsSystem).GetMethod("ReturnEntityState", flags)!.Invoke(pvs, [state]); }
        });
    }

    [Test]
    public async Task EmptyKnownUpdatesAvoidAllocationWithoutChangingBudgetsOrRemovalLists()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(2);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var map = server.System<SharedMapSystem>().CreateMap();
            target = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            server.EntMan.AddComponent<CandidateOwnerComponent>(target);
            server.EntMan.AddComponent<CandidateLateComponent>(target);
            server.PlayerMan.SetAttachedEntity(sessions[0], target);
        });
        await server.WaitRunTicks(12);
        await server.WaitPost(() =>
        {
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var em = server.EntMan;
            var meta = em.GetComponent<MetaDataComponent>(target);
            var now = server.ResolveDependency<IGameTiming>().CurTick;
            var baseline = now - 1;
            em.Dirty(target, em.GetComponent<CandidateOwnerComponent>(target));
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var original = typeof(PvsSystem).GetMethod("GetEntityState", flags)!
                .CreateDelegate<Func<ICommonSession?, EntityUid, GameTick, MetaDataComponent, PvsSession?, EntityState>>(pvs);
            var changed = typeof(PvsSystem).GetMethod("GetChangedEntityState", flags)!
                .CreateDelegate<Func<ICommonSession?, EntityUid, GameTick, MetaDataComponent, PvsSession?, EntityState?>>(pvs);
            var release = typeof(PvsSystem).GetMethod("ReturnEntityState", flags)!.CreateDelegate<Action<EntityState>>(pvs);
            var empty = original(sessions[1], target, baseline, meta, null);
            Assert.That(empty.Empty, Is.True);
            release(empty);
            Assert.That(changed(sessions[1], target, baseline, meta, null), Is.Null);

            long Measure(bool omit)
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 1024; i++)
                {
                    var state = omit ? changed(sessions[1], target, baseline, meta, null)
                        : original(sessions[1], target, baseline, meta, null);
                    if (state != null) release(state);
                }
                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
            Measure(false); Measure(true);
            var oldBytes = Measure(false);
            var newBytes = Measure(true);
            TestContext.Out.WriteLine($"Recipient-invisible known updates: old={oldBytes} bytes, new={newBytes} bytes; calls=1024");
            Assert.That(oldBytes, Is.GreaterThan(0));
            Assert.That(newBytes, Is.LessThan(oldBytes / 4));

            var filteredTimes = new double[7];
            for (var pass = 0; pass < filteredTimes.Length; pass++)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                for (var i = 0; i < 131072; i++)
                    _ = changed(sessions[1], target, baseline, meta, null);
                filteredTimes[pass] = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            Array.Sort(filteredTimes);
            TestContext.Out.WriteLine($"PVS_FILTERED_BUILD calls=131072; median_ms={filteredTimes[3]:F4}");

            // Use the real known-entity scheduling path, not just its allocation helper.
            var data = new PvsSession(sessions[1], null!)
            {
                FromTick = baseline, LastSerializedTick = baseline, ToSend = new(),
            };
            var entry = new PvsData { LastSeen = baseline, EntityLastAcked = baseline };
            object?[] args = [data, target, meta, meta.PvsData, entry, now, baseline];
            var accepted = typeof(PvsSystem).GetMethod("TryAddEntityState", flags)!.Invoke(pvs, args);
            Assert.That(accepted, Is.True);
            Assert.That(data.States, Is.Empty);
            Assert.That(data.Budget.DirtyCount, Is.EqualTo(1));
            Assert.That(data.ToSend, Has.Count.EqualTo(1));
            Assert.That(((PvsData)args[4]!).LastSeen, Is.EqualTo(now));
            Assert.That(((PvsData)args[4]!).EntityLastAcked, Is.EqualTo(baseline));

            void EqualPayloads(ICommonSession recipient)
            {
                var expected = original(recipient, target, baseline, meta, null);
                var actual = changed(recipient, target, baseline, meta, null);
                Assert.That(actual, Is.Not.Null);
                var serializer = server.ResolveDependency<Robust.Shared.Serialization.IRobustSerializer>();
                using var first = new System.IO.MemoryStream();
                using var second = new System.IO.MemoryStream();
                serializer.SerializeDirect(first, expected);
                serializer.SerializeDirect(second, actual!);
                Assert.That(second.ToArray(), Is.EqualTo(first.ToArray()));
                release(expected); release(actual!);
            }
            EqualPayloads(sessions[0]); // Owner still gets exactly the same state.
            em.RemoveComponent<CandidateLateComponent>(target);
            var removed = changed(sessions[1], target, baseline, meta, null);
            Assert.That(removed, Is.Not.Null);
            Assert.That(removed!.NetComponents, Is.Not.Null, "A component removal cannot be discarded as an empty update.");
            release(removed);
            EqualPayloads(sessions[1]);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FailingStateHandlerReturnsTemporaryLists(bool full)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(1);
        // Initialize cached network handlers through a complete frame before creating test entities.
        await server.WaitRunTicks(1);
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            var map = server.System<SharedMapSystem>().CreateMap();
            var uid = em.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            em.AddComponent<CandidateThrowComponent>(uid);
            var pool = (PvsComponentChangePool)typeof(PvsSystem)
                .GetField("_componentChangeListPool", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
            var primed = pool.Get();
            pool.Return(primed);
            var count = pool.CurrentThreadCacheCount;
            var setPool = (PvsNetComponentSetPool)typeof(PvsSystem)
                .GetField("_netComponentSetPool", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
            var primedSet = setPool.Get();
            setPool.Return(primedSet);
            var setCount = setPool.CurrentThreadCacheCount;
            var method = typeof(PvsSystem).GetMethod(full ? "GetFullEntityState" : "GetEntityState",
                BindingFlags.NonPublic | BindingFlags.Instance)!;
            object?[] args = full
                ? [sessions[0], uid, em.GetComponent<MetaDataComponent>(uid), null]
                : [sessions[0], uid, GameTick.Zero, em.GetComponent<MetaDataComponent>(uid), null];
            var failure = Assert.Throws<TargetInvocationException>(() => method.Invoke(pvs, args));
            Assert.That(failure!.InnerException, Is.TypeOf<InvalidOperationException>());
            Assert.That(pool.CurrentThreadCacheCount, Is.EqualTo(count));
            Assert.That(setPool.CurrentThreadCacheCount, Is.EqualTo(setCount));
            var returnedSet = setPool.Get();
            Assert.That(returnedSet, Is.Empty, "A failing full-state handler must release its partial component list.");
            setPool.Return(returnedSet);
            var returned = pool.Get();
            Assert.That(returned, Is.Empty, "A returned list must not retain successfully constructed component states.");
            pool.Return(returned);
        });
    }

    [Test]
    public async Task PreparationBudgetRetainsCandidatesFromTheScannedPrefix()
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(4);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            var map = server.System<SharedMapSystem>().CreateMap();
            target = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
        });
        await server.WaitRunTicks(12);
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            pvs.ProcessDisconnections();
            pvs.CacheSessionData(sessions);
            em.Dirty(target, em.GetComponent<TransformComponent>(target));
            var meta = em.GetComponent<MetaDataComponent>(target);
            var chunks = Enumerable.Range(0, 4097).Select(_ => new PvsChunk()).ToArray();
            foreach (var chunk in chunks) chunk.Contents.Add(new(target, meta));
            var original = sessions.Select(session => pvs.PlayerData[session].ChunkSet.ToArray()).ToArray();
            try
            {
                foreach (var session in sessions)
                {
                    var set = pvs.PlayerData[session].ChunkSet;
                    set.Clear();
                    foreach (var chunk in chunks) set.Add(chunk);
                }
                typeof(PvsSystem).GetMethod("PrepareComponentCandidates", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pvs, null);
                var ranges = (IDictionary)typeof(PvsSystem).GetField("_candidateRanges", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
                Assert.That(ranges.Contains(target), Is.True,
                    "Exceeding the reference budget must not erase already discovered shared candidates.");
            }
            finally
            {
                for (var i = 0; i < sessions.Length; i++)
                {
                    var set = pvs.PlayerData[sessions[i]].ChunkSet;
                    set.Clear();
                    foreach (var chunk in original[i]) set.Add(chunk);
                }
                typeof(PvsSystem).GetMethod("ClearComponentCandidates", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pvs, null);
            }
        });
    }

    [TestCase(false, false, false, false)]
    [TestCase(true, false, false, false)]
    [TestCase(false, true, false, false)]
    [TestCase(true, true, false, false)]
    [TestCase(false, false, true, false)]
    [TestCase(true, false, true, false)]
    [TestCase(false, true, true, false)]
    [TestCase(true, true, true, false)]
    [TestCase(false, true, true, true)]
    [TestCase(true, true, true, true)]
    [TestCase(false, false, true, false, false)]
    [TestCase(true, false, true, false, false)]
    [TestCase(false, true, true, true, false)]
    [TestCase(true, true, true, true, false)]
    public async Task SharedCandidateListsPreserveRecipientStatesOwnerAndComponentRemoval(
        bool asyncPvs, bool commonStates, bool advanceAck, bool pendingFull, bool candidates = true)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(4);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            server.CfgMan.SetCVar(PvsCommonStateCVars.Enabled, commonStates);
            server.CfgMan.SetCVar(PvsCandidateCacheCVars.Enabled, candidates);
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
            var recipient = em.GetComponent<CandidateRecipientComponent>(target);
            recipient.Value = "updated";
            em.Dirty(target, recipient);
            em.Dirty(target, em.GetComponent<CandidateOwnerComponent>(target));
            em.Dirty(target, em.GetComponent<TransformComponent>(target));
            em.Dirty(target, em.GetComponent<PhysicsComponent>(target));
            var meta = em.GetComponent<MetaDataComponent>(target);
            var tick = server.ResolveDependency<IGameTiming>().CurTick;
            var sharedBaseline = advanceAck ? tick - 1 : GameTick.Zero;
            foreach (var session in sessions)
            {
                var data = pvs.PlayerData[session];
                // The live path retains the previous FromTick until the next worker
                // updates the recipient. Cache preparation must use the CURRENT ACK.
                data.FromTick = GameTick.Zero;
                data.LastReceivedAck = sharedBaseline;
                data.RequestedFull = pendingFull;
                data.QueuedAck = pendingFull;
            }
            Prepare();
            var ranges = (IDictionary)Field("_candidateRanges");
            Assert.That(ranges.Contains(target), Is.EqualTo(candidates), "Exercise both the shared filter and the uncached reference path.");
            var sharing = candidates && commonStates;
            var shared = (IDictionary)Field("_commonStates");
            Assert.That(shared.Count, sharing ? Is.GreaterThan(0) : Is.Zero);
            IComponentState? commonTransform = null;
            IComponentState? commonPhysics = null;
            var transformsByBaseline = new Dictionary<GameTick, IComponentState?>();
            var physicsByBaseline = new Dictionary<GameTick, IComponentState?>();
            try
            {
                foreach (var session in sessions)
                {
                    // Healthy and delayed receivers take different iteration paths.
                    foreach (var baseline in new[] { tick - 1, GameTick.Zero })
                    {
                        var state = (EntityState)Call("GetEntityState", session, target, baseline, meta, null)!;
                        try
                        {
                            var transformId = em.ComponentFactory.GetRegistration<TransformComponent>().NetID!.Value;
                            if (sharing && (baseline == sharedBaseline || pendingFull && baseline == GameTick.Zero))
                            {
                                var transform = state.ComponentChanges.Value.Single(c => c.NetID == transformId).State;
                                if (transformsByBaseline.TryGetValue(baseline, out var previousTransform))
                                    Assert.That(transform, Is.SameAs(previousTransform));
                                transformsByBaseline[baseline] = transform;
                                if (baseline == sharedBaseline) commonTransform = transform;
                                var physics = state.ComponentChanges.Value.Select(c => c.State)
                                    .OfType<PhysicsComponentState>().Single();
                                if (physicsByBaseline.TryGetValue(baseline, out var previousPhysics))
                                    Assert.That(physics, Is.SameAs(previousPhysics));
                                physicsByBaseline[baseline] = physics;
                                if (baseline == sharedBaseline) commonPhysics = physics;
                            }
                            var values = state.ComponentChanges.Value.Select(x => x.State).OfType<CandidateState>().ToArray();
                            Assert.That(values.Count(x => x.Value == "owner"), Is.EqualTo(session == sessions[0] ? 1 : 0));
                            Assert.That(values.Count(x => x.Value == "updated:" + session.Name),
                                Is.EqualTo(session == sessions[3] ? 0 : 1));
                        }
                        finally { Call("ReturnEntityState", state); }
                    }
                }

                if (sharing)
                {
                    // Same-tick writes do not advance LastModifiedTick. They must still
                    // bypass an already populated native snapshot.
                    server.System<SharedTransformSystem>().SetLocalPosition(target, new Vector2(2, 0));
                    var changed = (EntityState)Call("GetEntityState", sessions[0], target, sharedBaseline, meta, null)!;
                    try
                    {
                        var transform = changed.ComponentChanges.Value.Select(c => c.State).OfType<TransformComponentState>().Single();
                        Assert.That(transform.LocalPosition, Is.EqualTo(new Vector2(2, 0)));
                        Assert.That(transform, Is.Not.SameAs(commonTransform));
                    }
                    finally { Call("ReturnEntityState", changed); }

                    var body = em.GetComponent<PhysicsComponent>(target);
                    var modified = body.LastModifiedTick;
                    // This serialization-only body has no fixtures to wake. Change the
                    // networked value without asking the collision system to activate it.
                    Assert.That(server.System<SharedPhysicsSystem>().SetLinearVelocity(target,
                        new Vector2(3, 4), wakeBody: false, body: body), Is.True);
                    Assert.That(body.LinearVelocity, Is.EqualTo(new Vector2(3, 4)));
                    Assert.That(body.LastModifiedTick, Is.EqualTo(modified), "Exercise a mutation within the same dirty tick.");
                    var changedPhysics = (EntityState)Call("GetEntityState", sessions[0], target, sharedBaseline, meta, null)!;
                    try
                    {
                        var physics = changedPhysics.ComponentChanges.Value.Select(c => c.State)
                            .OfType<PhysicsComponentState>().Single();
                        Assert.That(physics.LinearVelocity, Is.EqualTo(new Vector2(3, 4)));
                        Assert.That(physics, Is.Not.SameAs(commonPhysics));
                    }
                    finally { Call("ReturnEntityState", changedPhysics); }
                }

                if (sharing && advanceAck)
                {
                    // A forced dirty field changes the delta mask without changing the
                    // native input values or LastModifiedTick. Such a snapshot is stale.
                    var xform = em.GetComponent<TransformComponent>(target);
                    xform.LastUnclassifiedDirty = sharedBaseline;
                    Array.Fill(xform.LastModifiedFields, sharedBaseline);
                    var fields = em.ComponentFactory.GetRegistration<TransformComponent>().NetworkedFieldLookup;
                    xform.LastModifiedFields[fields[nameof(TransformComponent.LocalPosition)]] = tick;
                    Call("ClearComponentCandidates");
                    Prepare();
                    var first = (EntityState)Call("GetEntityState", sessions[0], target, sharedBaseline, meta, null)!;
                    TransformComponentDeltaState previousDelta;
                    try
                    {
                        previousDelta = first.ComponentChanges.Value.Select(c => c.State)
                            .OfType<TransformComponentDeltaState>().Single();
                    }
                    finally { Call("ReturnEntityState", first); }
                    var beforeDirty = xform.LastModifiedTick;
                    em.DirtyField(target, xform, nameof(TransformComponent.LocalRotation));
                    Assert.That(xform.LastModifiedTick, Is.EqualTo(beforeDirty));
                    var forced = (EntityState)Call("GetEntityState", sessions[1], target, sharedBaseline, meta, null)!;
                    try
                    {
                        var delta = forced.ComponentChanges.Value.Select(c => c.State)
                            .OfType<TransformComponentDeltaState>().Single();
                        Assert.That(delta, Is.Not.SameAs(previousDelta));
                        Assert.That(delta.ChangedFields & (1UL << fields[nameof(TransformComponent.LocalRotation)]), Is.Not.Zero);
                    }
                    finally { Call("ReturnEntityState", forced); }
                }

                // Structural changes after preparation must not hide a new network component.
                em.AddComponent<CandidateLateComponent>(target);
                var added = (EntityState)Call("GetEntityState", sessions[0], target, tick - 1, meta, null)!;
                try
                {
                    Assert.That(added.ComponentChanges.Value.Select(x => x.State).OfType<CandidateState>()
                        .Select(x => x.Value), Does.Contain("late"));
                }
                finally { Call("ReturnEntityState", added); }

                // A component removal must enumerate the complete current allowed list.
                var ownerId = em.ComponentFactory.GetRegistration<CandidateOwnerComponent>().NetID!.Value;
                var recipientId = em.ComponentFactory.GetRegistration<CandidateRecipientComponent>().NetID!.Value;
                em.RemoveComponent<CandidateOwnerComponent>(target);
                Prepare();
                var removed = (EntityState)Call("GetEntityState", sessions[0], target, tick - 1, meta, null)!;
                try
                {
                    Assert.That(removed.NetComponents, Does.Not.Contain(ownerId));
                    Assert.That(removed.NetComponents, Does.Contain(recipientId));
                    Assert.That(removed.NetComponents!.Count, Is.EqualTo(meta.NetComponents.Count));
                }
                finally { Call("ReturnEntityState", removed); }
            }
            finally
            {
                Call("ClearComponentCandidates");
                Assert.That(ranges.Count, Is.Zero);
                Assert.That(((IList)Field("_candidateComponents")).Count, Is.Zero);
                Assert.That(shared.Count, Is.Zero);
                foreach (var slot in (IList)Field("_commonStateSlots"))
                    Assert.That(slot!.GetType().GetField("Next")!.GetValue(slot), Is.Null);
            }

            void Prepare() => Call("BeforeSerializeStates");
            object Field(string name) => typeof(PvsSystem).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
            object? Call(string name, params object?[] args) => typeof(PvsSystem)
                .GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(pvs, args);
        });
    }
}

[RegisterComponent, NetworkedComponent]
public sealed partial class CandidateOwnerComponent : Component
{
    public override bool SendOnlyToOwner => true;
}

[RegisterComponent, NetworkedComponent]
public sealed partial class CandidateThrowComponent : Component;

[RegisterComponent, NetworkedComponent]
public sealed partial class CandidateLateComponent : Component;

[RegisterComponent, NetworkedComponent]
public sealed partial class CandidateRecipientComponent : Component
{
    public override bool SessionSpecific => true;
    public string Value = "initial";
    public string Denied = "";
}

[Serializable, NetSerializable]
public sealed class CandidateState(string value) : IComponentState
{
    public readonly string Value = value;
}

public sealed class CandidateTestSystem : EntitySystem
{
    public override void Initialize()
    {
        SubscribeLocalEvent<CandidateThrowComponent, ComponentGetState>((EntityUid _, CandidateThrowComponent _, ref ComponentGetState ev) =>
            throw new InvalidOperationException("Intentional GetState failure."));
        SubscribeLocalEvent<CandidateOwnerComponent, ComponentGetState>((EntityUid _, CandidateOwnerComponent _, ref ComponentGetState ev) =>
            ev.State = new CandidateState("owner"));
        SubscribeLocalEvent<CandidateLateComponent, ComponentGetState>((EntityUid _, CandidateLateComponent _, ref ComponentGetState ev) =>
            ev.State = new CandidateState("late"));
        SubscribeLocalEvent<CandidateRecipientComponent, ComponentGetState>((EntityUid _, CandidateRecipientComponent comp, ref ComponentGetState ev) =>
            ev.State = new CandidateState(comp.Value + ":" + ev.Player?.Name));
        SubscribeLocalEvent<CandidateRecipientComponent, ComponentGetStateAttemptEvent>((EntityUid _, CandidateRecipientComponent comp, ref ComponentGetStateAttemptEvent ev) =>
            ev.Cancelled = ev.Player?.Name == comp.Denied);
    }
}
