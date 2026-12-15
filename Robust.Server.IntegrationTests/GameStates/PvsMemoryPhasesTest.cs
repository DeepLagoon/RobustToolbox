using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
[NonParallelizable]
[Explicit("Measures unqueued storage phases separately from the lifecycle series.")]
public sealed class PvsMemoryPhasesTest : RobustIntegrationTest
{
    [Test]
    public async Task ExpandAndClearColdSlots()
    {
        const int sessionsCount = 32;
        const int growth = 16_384;
        const int initial = 256;
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        using var server = StartServer(new ServerIntegrationOptions
        {
            Pool = false,
            CVarOverrides =
            {
                ["net.pvs_entity_initial"] = initial.ToString(),
                ["net.pvs_entity_growth"] = growth.ToString(),
                ["thread.parallel_count"] = "2"
            }
        });
        await server.WaitIdleAsync();
        var players = await server.AddDummySessions(sessionsCount);
        var pvs = server.System<PvsSystem>();
        var type = typeof(PvsSystem);
        var expand = type.GetMethod("ExpandEntityCapacity", privateInstance)!.CreateDelegate<Action>(pvs);
        var job = type.GetField("_deletionJob", privateInstance)!.GetValue(pvs)!;
        var execute = job.GetType().GetMethod("Execute")!.CreateDelegate<Action<int>>(job);
        var sessions = (IList)job.GetType().GetField("Sessions")!.GetValue(job)!;
        var toClear = (IList)job.GetType().GetField("ToClear")!.GetValue(job)!;
        var rows = new object[11];
        var indices = new PvsIndex[growth];
        await server.WaitAssertion(() =>
        {
            pvs.CacheSessionData(players);
            foreach (var session in pvs.PlayerData.Values)
                sessions.Add(session);
            try
            {
                for (var trial = 0; trial < rows.Length; trial++)
                {
                    var first = initial + trial * growth;
                    for (var slot = 0; slot < indices.Length; slot++)
                        indices[slot] = new PvsIndex(first + slot);
                    foreach (var index in indices)
                        toClear.Add(index);

                    var t0 = Stopwatch.GetTimestamp();
                    expand();
                    var t1 = Stopwatch.GetTimestamp();
                    // Matched cold pages. Use the job body directly so the scheduler,
                    // ACK quarantine and map unloading are outside this measurement.
                    for (var session = 0; session < sessionsCount; session++)
                        execute(session);
                    var t2 = Stopwatch.GetTimestamp();
                    toClear.Clear();
                    Assert.That(first + growth, Is.EqualTo(pvs.PlayerData.Values.First().DataMemory.CurrentSize));
                    rows[trial] = new
                    {
                        trial, warmup = trial == 0, sessionsCount, growth, first,
                        expandMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds,
                        clearMs = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds
                    };
                }
            }
            finally
            {
                sessions.Clear();
                toClear.Clear();
            }
        });

        File.WriteAllLines(Environment.GetEnvironmentVariable("PVS_MEMORY_JSONL")!, rows.Select(row => JsonSerializer.Serialize(row)));
    }
}
