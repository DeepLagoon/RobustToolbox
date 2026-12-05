using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Serialization;
using Robust.Shared.Utility;
using Stopwatch = System.Diagnostics.Stopwatch;
using NetworkGameState = Robust.Shared.GameStates.GameState;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture, NonParallelizable]
public sealed class PvsNetComponentSetPoolTests : RobustIntegrationTest
{
    [Test]
    public void EmptyStorageIsBoundedAndSimultaneousBorrowersAreIndependent()
    {
        var pool = new PvsNetComponentSetPool();
        var sets = Enumerable.Range(0, 512).Select(_ => pool.Get()).ToArray();
        Assert.That(sets.Distinct().Count(), Is.EqualTo(sets.Length));
        foreach (var set in sets) { set.Add(ushort.MaxValue); pool.Return(set); }
        Assert.That(pool.CurrentThreadCacheCount, Is.LessThanOrEqualTo(256));
        for (var i = 0; i < 512; i++)
        {
            var set = pool.Get();
            Assert.That(set, Is.Empty);
            pool.Return(set);
        }
        Parallel.For(0, 64, i =>
        {
            var first = pool.Get(); var second = pool.Get();
            Assert.That(second, Is.Not.SameAs(first));
            Assert.That(first, Is.Empty); Assert.That(second, Is.Empty);
            first.Add((ushort)i);
            Assert.That(second, Is.Empty);
            pool.Return(first); pool.Return(second);
        });
    }

    [Test]
    public void LargeSetsStayOutOfTheWorkerCache()
    {
        var pool = new PvsNetComponentSetPool();
        var before = pool.CurrentThreadCacheCount;
        var large = new HashSet<ushort>();
        large.EnsureCapacity(4096);
        large.Add(ushort.MaxValue);
        pool.Return(large);
        Assert.That(pool.CurrentThreadCacheCount, Is.EqualTo(before));
        Assert.That(large, Is.Empty);
    }

    [TestCase(4, false, false, false)]
    [TestCase(16, false, false, false)]
    [TestCase(16, true, false, false)]
    [TestCase(16, true, true, false)]
    [TestCase(16, false, true, true)]
    public async Task FullVisibilityPreparationAndSerializationMatchSharedPool(int viewers, bool entrySizing, bool stringSizes, bool buildOnly)
    {
        using var server = StartServer(new ServerIntegrationOptions
        {
            Pool = false,
            InitIoC = () =>
            {
                if (stringSizes)
                    IoCManager.Register<IRobustMappedStringSerializer, RobustMappedStringSerializer>(true);
            },
        });
        await server.WaitIdleAsync();
        var players = await server.AddDummySessions(viewers);
        await server.WaitRunTicks(12);
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var pvs = server.System<PvsSystem>();
            server.CfgMan.SetCVar(CVars.NetPvsAsync, false);
            pvs.ProcessDisconnections();
            var map = server.System<SharedMapSystem>().CreateMap();
            var targets = Enumerable.Range(0, 32).Select(i =>
            {
                var uid = em.SpawnEntity(null, new EntityCoordinates(map, new Vector2(i, 0)));
                em.AddComponent<PhysicsComponent>(uid);
                em.AddComponent<CandidateOwnerComponent>(uid);
                var recipient = em.AddComponent<CandidateRecipientComponent>(uid);
                recipient.Denied = players[^1].Name;
                if (stringSizes)
                    server.System<MetaDataSystem>().SetEntityDescription(uid, new string('Ж', 257));
                return (Uid: uid, Meta: em.GetComponent<MetaDataComponent>(uid));
            }).ToArray();
            server.PlayerMan.SetAttachedEntity(players[0], targets[0].Uid);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var pool = (PvsNetComponentSetPool)typeof(PvsSystem).GetField("_netComponentSetPool", flags)!.GetValue(pvs)!;
            var construct = typeof(PvsSystem).GetMethod("GetFullEntityState", flags)!
                .CreateDelegate<Func<ICommonSession, EntityUid, MetaDataComponent, PvsSession?, EntityState>>(pvs);
            var serializer = server.ResolveDependency<IRobustSerializer>();
            if (stringSizes)
                Assert.That(server.ResolveDependency<IRobustMappedStringSerializer>(), Is.TypeOf<RobustMappedStringSerializer>(),
                    "Exercise the production string codec, not the integration no-op replacement.");
            var sessions = players.Select(p => new PvsSession(p, null!)).ToArray();
            var optimizedCounting = true;
            void SetMode(bool optimized)
            {
                // This case compares the old/new exact size calculation with the
                // current pool enabled on both sides, including real GetState/write.
                pool.UseThreadCache = stringSizes || optimized;
                optimizedCounting = optimized;
            }

            void Build(int player)
            {
                foreach (var (uid, meta) in targets)
                {
                    var state = construct(players[player], uid, meta, null);
                    sessions[player].States.Add(state);
                    if (entrySizing)
                        _ = stringSizes && !optimizedCounting
                            ? ReferenceStringSizeCounter.Measure(serializer, state)
                            : PvsStateSizeCounter.Measure(serializer, state);
                }
            }
            void Serialize(int player, Stream target)
            {
                var state = new NetworkGameState(default, server.Timing.CurTick, 0,
                    sessions[player].States, sessions[player].PlayerStates, sessions[player].Deletions);
                using var buffer = PvsWriteBuffer.Rent(target);
                serializer.SerializeDirect(buffer, state); buffer.Flush();
            }
            byte[][] Bytes(bool local)
            {
                SetMode(local);
                return Enumerable.Range(0, viewers).Select(player =>
                {
                    try
                    {
                        Build(player);
                        using var stream = new MemoryStream(); Serialize(player, stream);
                        return stream.ToArray();
                    }
                    finally { pvs.ClearSessionState(sessions[player]); }
                }).ToArray();
            }
            var expected = Bytes(false); var actual = Bytes(true);
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(expected[0], Is.Not.EqualTo(expected[^1]), "Owner/session filters must remain recipient-specific.");
            double Measure(bool local)
            {
                SetMode(local);
                var started = Stopwatch.GetTimestamp();
                Parallel.For(0, viewers, new ParallelOptions { MaxDegreeOfParallelism = 4 }, player =>
                {
                    using var stream = RobustMemoryManager.GetMemoryStream();
                    for (var batch = 0; batch < 128; batch++)
                    {
                        stream.Position = 0; stream.SetLength(0);
                        try { Build(player); if (!buildOnly) Serialize(player, stream); }
                        finally { pvs.ClearSessionState(sessions[player]); }
                    }
                });
                return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            try
            {
                Measure(false); Measure(true);
                var shared = new double[7]; var local = new double[7];
                for (var i = 0; i < 7; i++)
                {
                    if ((i & 1) == 0) { shared[i] = Measure(false); local[i] = Measure(true); }
                    else { local[i] = Measure(true); shared[i] = Measure(false); }
                }
                Array.Sort(shared); Array.Sort(local);
                var label = buildOnly ? "PVS_BUILD_ONLY" : stringSizes ? "PVS_FULL_STRING_SIZE" : "PVS_FULL_SET_POOL";
                TestContext.Out.WriteLine($"{label} viewers={viewers}; entry_sizing={entrySizing}; entities=32; batches=128; " +
                    $"shared_ms={shared[3]:F4}; local_ms={local[3]:F4}; payload_bytes={actual.Sum(p => p.Length)}; " +
                    $"wire_sha256={Convert.ToHexString(SHA256.HashData(actual.SelectMany(p => p).ToArray()))}");
            }
            finally { pool.UseThreadCache = true; }
        });
    }
}
