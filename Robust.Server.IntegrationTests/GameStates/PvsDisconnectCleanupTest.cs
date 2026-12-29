using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.Diagnostics;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsDisconnectCleanupTest : RobustIntegrationTest
{
    [TestCase(2)]
    [TestCase(200)]
    public async Task BulkRetirementPartitionsWritesByRecipientAndKeepsDictionariesOnTheGameThread(int players)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(players);
        await server.WaitPost(() =>
        {
            var entities = server.EntMan;
            var pvs = server.System<PvsSystem>();
            server.CfgMan.SetCVar(CVars.NetForceAckThreshold, 2);
            pvs.ProcessDisconnections();
            pvs.CacheSessionData(sessions);
            var map = server.System<SharedMapSystem>().CreateMap();
            var kept = entities.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var keep = entities.GetComponent<MetaDataComponent>(kept).PvsData;
            var retired = Enumerable.Range(0, 1024).Select(_ => entities.SpawnEntity(null, new EntityCoordinates(map, Vector2.One))).ToArray();
            var indexes = retired.Select(uid => entities.GetComponent<MetaDataComponent>(uid).PvsData).ToArray();
            foreach (var session in sessions)
            {
                var data = pvs.PlayerData[session];
                data.DataMemory.GetRef(keep.Index).LastSeen = new GameTick(17);
                foreach (var index in indexes.Append(keep))
                {
                    // Exercise both the dense retirement list and sparse pending-update path.
                    if (session != sessions[0] || index == keep || index.Index % 16 == 0)
                        data.PendingUpdates.Add(index, new(GameTick.Zero, new GameTick(1), GameTick.Zero));
                    if (index == keep) continue;
                    ref var entry = ref data.DataMemory.GetRef(index.Index);
                    entry.LastSeen = new GameTick(10); entry.LastLeftView = new GameTick(11);
                    entry.EntityLastAcked = new GameTick(12); entry.ByteDeferredTick = new GameTick(13);
                }
            }
            foreach (var uid in retired) entities.DeleteEntity(uid);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            void Process()
            {
                // Advance the dirty-ring end-of-tick contract together with the
                // quarantine clock, so subsequent real allocations remain valid.
                for (var tick = 0; tick <= pvs.ForceAckThreshold; tick++)
                {
                    typeof(PvsSystem).GetMethod("CleanupDirty", flags)!.Invoke(pvs, null);
                    server.Timing.CurTick += 1;
                }
                typeof(PvsSystem).GetMethod("ProcessDeletions", flags)!.Invoke(pvs, null);
            }
            var collect = typeof(PvsSystem).GetMethod("CollectMemoryCounters", flags)!
                .CreateDelegate<Action<MemoryDiagnosticCounters>>(pvs);
            var counters = new MemoryDiagnosticCounters();
            Process(); // Quarantine before retired indices are touched by workers.
            collect(counters);
            var assigned = counters.Values["pvs.assigned_entities"];
            Assert.That(assigned, Is.GreaterThanOrEqualTo(indexes.Length + 1));
            Process();
            collect(counters);
            Assert.That(counters.Values["pvs.assigned_entities"], Is.EqualTo(assigned - indexes.Length));
            var job = typeof(PvsSystem).GetField("_deletionJob", flags)!.GetValue(pvs)!;
            Assert.That(job.GetType().GetProperty("Count")!.GetValue(job), Is.EqualTo(players),
                "A mutable recipient region must belong to exactly one deletion work item.");
            foreach (var session in sessions)
                Assert.That(pvs.PlayerData[session].PendingUpdates.Keys, Is.EquivalentTo(new[] { keep }),
                    "Mutable dictionaries must be cleaned before asynchronous page writes start.");
            typeof(PvsSystem).GetMethod("WaitDeletionTask", flags)!.Invoke(pvs, null);
            var retained = (List<PvsSession>)job.GetType().GetField("Sessions")!.GetValue(job)!;
            Assert.That(retained, Is.Empty, "A completed deletion job must release recipient references.");
            foreach (var session in sessions)
            {
                var data = pvs.PlayerData[session];
                Assert.That(data.DataMemory.GetRef(keep.Index).LastSeen, Is.EqualTo(new GameTick(17)));
                foreach (var index in indexes)
                {
                    ref var entry = ref data.DataMemory.GetRef(index.Index);
                    Assert.That(entry.LastSeen, Is.EqualTo(GameTick.Zero));
                    Assert.That(entry.LastLeftView, Is.EqualTo(GameTick.Zero));
                    Assert.That(entry.EntityLastAcked, Is.EqualTo(GameTick.Zero));
                    Assert.That(entry.ByteDeferredTick, Is.EqualTo(GameTick.Zero));
                }
            }
            Process(); // Return fully cleared cells to the free list.
            pvs.ProcessDisconnections();
            Assert.That(pvs.PlayerData[sessions[0]].DataMemory.AllocatedPageCount, Is.GreaterThan(1),
                "Keep recently returned pages available during rapid map replacement.");

            // At 200 viewers the per-frame allowance is only one of the five pages.
            var clean = typeof(PvsSystem).GetMethod("CleanupDirty", flags)!.CreateDelegate<Action>(pvs);
            for (var i = 0; i < server.Timing.TickRate * PvsSystem.RetiredPageGraceSeconds; i++)
            {
                clean();
                server.Timing.CurTick += 1;
            }
            for (var i = 0; i < 5; i++)
                pvs.ProcessDisconnections();
            collect(counters);
            Assert.That(counters.Values["pvs.retired_pages_pending"], Is.Zero);
            foreach (var session in sessions)
                Assert.That(pvs.PlayerData[session].DataMemory.AllocatedPageCount, Is.EqualTo(1),
                    "A connected recipient should keep only the page containing its live entity.");
            var replacement = entities.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            var reused = entities.GetComponent<MetaDataComponent>(replacement).PvsData;
            Assert.That(indexes, Does.Contain(reused));
            foreach (var session in sessions)
                Assert.That(pvs.PlayerData[session].DataMemory.GetRef(reused.Index).LastSeen, Is.EqualTo(GameTick.Zero));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DisconnectedSessionReleasesStorageAndLeavesNoPendingReference(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        ICommonSession session = null!;
        PvsSessionMemory memory = null!;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            session = server.PlayerMan.Sessions.Single();
            var map = server.System<SharedMapSystem>().CreateMap();
            var player = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 15);
        await server.WaitAssertion(() => memory = server.System<PvsSystem>().PlayerData[session].DataMemory);
        await client.WaitPost(() => client.ResolveDependency<IClientNetManager>().ClientDisconnect("test"));
        await server.WaitRunTicks(5);
        await client.WaitRunTicks(5);
        await server.WaitAssertion(() =>
        {
            var pvs = server.System<PvsSystem>();
            Assert.That(pvs.PlayerData.ContainsKey(session), Is.False);
            Assert.That(memory.CurrentSize, Is.Zero);
            Assert.That(memory.AllocatedPageCount, Is.Zero);
            Assert.Throws<IndexOutOfRangeException>(() => { memory.GetRef(0).LastSeen = default; });
            var pending = (List<ICommonSession>)typeof(PvsSystem)
                .GetField("_disconnected", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
            Assert.That(pending, Is.Empty, "PVS must not retain disconnected sessions between frames.");
            pvs.ProcessDisconnections();
            Assert.That(pending, Is.Empty);
        });
    }

    [Test]
    public void ReclamationPreservesEveryKindOfLiveEntryAndHandlesReusedSlots()
    {
        const int stride = PvsSessionMemory.EntriesPerPage;
        var memory = new PvsSessionMemory(5 * stride);
        memory.GetRef(0).LastSeen = new GameTick(2);
        memory.GetRef(stride + 1).LastLeftView = new GameTick(3);
        memory.GetRef(3 * stride - 1).EntityLastAcked = new GameTick(4);
        memory.GetRef(3 * stride).ByteDeferredTick = new GameTick(5);
        memory.GetRef(4 * stride).LastSeen = new GameTick(6);
        memory.ClearEntry(4 * stride);
        memory.Resize(6 * stride);
        for (var i = 0; i < 6; i++)
            memory.TrimEmptyPage(i);

        Assert.That(memory.AllocatedPageCount, Is.EqualTo(4));
        Assert.That(memory.Read(0).LastSeen.Value, Is.EqualTo(2u));
        Assert.That(memory.Read(stride + 1).LastLeftView.Value, Is.EqualTo(3u));
        Assert.That(memory.Read(3 * stride - 1).EntityLastAcked.Value, Is.EqualTo(4u));
        Assert.That(memory.Read(3 * stride).ByteDeferredTick.Value, Is.EqualTo(5u));
        Assert.That(memory.Read(4 * stride).LastSeen.Value, Is.Zero);

        memory.GetRef(4 * stride).LastSeen = new GameTick(7);
        memory.TrimEmptyPage(4);
        Assert.That(memory.Read(4 * stride).LastSeen.Value, Is.EqualTo(7u));
    }

    [Test]
    public void ClearingAnUnallocatedPageDoesNotCreateIt()
    {
        var otherPage = PvsSessionMemory.EntriesPerPage;
        var memory = new PvsSessionMemory(otherPage + 1);
        memory.GetRef(0).LastSeen = new GameTick(10);
        memory.ClearEntry(otherPage);
        Assert.That(memory.Read(otherPage).LastSeen, Is.EqualTo(GameTick.Zero));
        Assert.That(memory.AllocatedPageCount, Is.EqualTo(1));
        memory.ClearEntry(0);
        Assert.That(memory.Read(0).LastSeen, Is.EqualTo(GameTick.Zero));
        memory.Clear();
        Assert.That(memory.AllocatedPageCount, Is.Zero);
    }
}
