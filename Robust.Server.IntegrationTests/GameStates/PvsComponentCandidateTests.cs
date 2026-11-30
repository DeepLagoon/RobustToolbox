using System;
using System.Collections;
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
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsComponentCandidateTests : RobustIntegrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedCandidateListsPreserveRecipientStatesOwnerAndComponentRemoval(bool asyncPvs)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(4);
        EntityUid target = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            var map = server.System<SharedMapSystem>().CreateMap();
            foreach (var session in sessions)
            {
                var viewer = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
                server.PlayerMan.SetAttachedEntity(session, viewer);
                server.PlayerMan.JoinGame(session);
            }
            target = sessions[0].AttachedEntity!.Value;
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
            var meta = em.GetComponent<MetaDataComponent>(target);
            var tick = server.ResolveDependency<IGameTiming>().CurTick;
            Prepare();
            var ranges = (IDictionary)Field("_candidateRanges");
            Assert.That(ranges.Contains(target), Is.True, "This test must exercise the shared filter.");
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
                            var values = state.ComponentChanges.Value.Select(x => x.State).OfType<CandidateState>().ToArray();
                            Assert.That(values.Count(x => x.Value == "owner"), Is.EqualTo(session == sessions[0] ? 1 : 0));
                            Assert.That(values.Count(x => x.Value == "updated:" + session.Name),
                                Is.EqualTo(session == sessions[3] ? 0 : 1));
                        }
                        finally { Call("ReturnEntityState", state); }
                    }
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
