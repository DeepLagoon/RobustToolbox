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

    [TestCase(false)]
    [TestCase(true)]
    public async Task OnlyEquivalentPositionDeltasCanShareAFrame(bool global)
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
            if (global)
                server.System<PvsOverrideSystem>().AddGlobalOverride(uid);
            else
                server.EntMan.AddComponent<EyeComponent>(uid);
        });
        await RunTicksSync(server, client, 5);
        await server.WaitPost(() => server.System<SharedTransformSystem>().SetLocalRotation(uid, new Angle(0.5)));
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
            var baseline = now - 1;
            var first = new PvsSession(server.PlayerMan.Sessions.Single(), null!);
            var second = new PvsSession(Mock.Of<ICommonSession>(), null!);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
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

            try
            {
                transforms.SetLocalPosition(uid, new Vector2(5, 6));
                typeof(PvsSystem).GetField("_candidateTick", flags)!.SetValue(pvs, now);
                typeof(PvsSystem).GetField("_candidateFromTick", flags)!.SetValue(pvs, now - 5);
                if (global)
                    Invoke("CacheGlobalOverrides");
                else
                    Invoke("PrepareCandidate", new PvsChunk.ChunkEntity(uid, meta), 100);
                Invoke("PreparePositionDeltas");
                Assert.That(slots.Contains(uid), Is.True);
                var original = Build(first, baseline);
                var bytes = Bytes(original);
                Assert.That(original.ComponentChanges.Value, Is.InstanceOf<List<ComponentChange>>());
                pvs.ClearSessionState(first);
                var shared = Build(second, baseline);
                Assert.That(shared, Is.Not.SameAs(original));
                Assert.That(shared.ComponentChanges.Value, Is.InstanceOf<ComponentChange[]>());
                Assert.That(Bytes(shared), Is.EqualTo(bytes));
                pvs.ClearSessionState(second);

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
                pvs.ClearSessionState(first);
                pvs.ClearSessionState(second);
                slots.Clear();
                Invoke("ClearComponentCandidates");
            }
        });
    }
}
