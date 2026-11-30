using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsStableVisibilityTest : RobustIntegrationTest
{
    [TestCase(false, 0)]
    [TestCase(true, 4)]
    public async Task StableVisibilityStillSendsChangesAndSameCountReplacementLeavesCorrectly(bool asyncPvs, int workers)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        EntityUid map = default, first = default, second = default, player = default;
        NetEntity firstNet = default, secondNet = default;
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asyncPvs);
            server.CfgMan.SetCVar(CVars.ThreadParallelCount, workers);
            map = server.System<SharedMapSystem>().CreateMap();
            player = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.Zero));
            first = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, Vector2.One));
            second = server.EntMan.SpawnEntity(null, new EntityCoordinates(map, new Vector2(100, 100)));
            firstNet = server.EntMan.GetNetEntity(first);
            secondNet = server.EntMan.GetNetEntity(second);
            server.System<MetaDataSystem>().SetEntityName(first, "first");
            server.System<MetaDataSystem>().SetEntityName(second, "second");
            var session = server.PlayerMan.Sessions.Single();
            server.PlayerMan.SetAttachedEntity(session, player);
            server.PlayerMan.JoinGame(session);
        });
        await RunTicksSync(server, client, 20);
        await client.WaitAssertion(() =>
        {
            var metadata = client.MetaData(client.EntMan.GetEntity(firstNet));
            Assert.That(metadata.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
            Assert.That(metadata.EntityName, Is.EqualTo("first"));
        });

        for (var generation = 0; generation < 5; generation++)
        {
            var name = $"first-{generation}";
            await server.WaitPost(() => server.System<MetaDataSystem>().SetEntityName(first, name));
            await RunTicksSync(server, client, 10);
            await client.WaitAssertion(() =>
            {
                var metadata = client.MetaData(client.EntMan.GetEntity(firstNet));
                Assert.That(metadata.EntityName, Is.EqualTo(name));
                Assert.That(metadata.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
            });
        }

        var near = Vector2.One * (PvsSystem.ChunkSize / 2);
        await server.WaitPost(() =>
        {
            var transforms = server.System<SharedTransformSystem>();
            transforms.SetCoordinates(first, new EntityCoordinates(map, near));
            transforms.SetCoordinates(second, new EntityCoordinates(map, near + Vector2.UnitX * PvsSystem.ChunkSize));
        });
        // Cross the equal-distance line: chunk order changes while both objects remain visible.
        foreach (var side in new[] { -.1f, .1f, -.1f, .1f })
        {
            var name = "reordered-" + side;
            await server.WaitPost(() =>
            {
                server.System<SharedTransformSystem>().SetCoordinates(player,
                    new EntityCoordinates(map, new Vector2(PvsSystem.ChunkSize + side, near.Y)));
                server.System<MetaDataSystem>().SetEntityName(first, name);
            });
            await RunTicksSync(server, client, 10);
            await client.WaitAssertion(() =>
            {
                Assert.That(client.MetaData(client.EntMan.GetEntity(firstNet)).Flags.HasFlag(MetaDataFlags.Detached), Is.False);
                Assert.That(client.MetaData(client.EntMan.GetEntity(secondNet)).Flags.HasFlag(MetaDataFlags.Detached), Is.False);
                Assert.That(client.MetaData(client.EntMan.GetEntity(firstNet)).EntityName, Is.EqualTo(name));
            });
        }
        await server.WaitPost(() => server.System<SharedTransformSystem>().SetCoordinates(player,
            new EntityCoordinates(map, Vector2.Zero)));

        async Task Swap(bool firstVisible)
        {
            await server.WaitPost(() =>
            {
                var transforms = server.System<SharedTransformSystem>();
                transforms.SetCoordinates(first, new EntityCoordinates(map,
                    firstVisible ? Vector2.One : new Vector2(100, 100)));
                transforms.SetCoordinates(second, new EntityCoordinates(map,
                    firstVisible ? new Vector2(100, 100) : Vector2.One));
            });
            await RunTicksSync(server, client, 20);
            await client.WaitAssertion(() =>
            {
                Assert.That(client.MetaData(client.EntMan.GetEntity(firstNet)).Flags.HasFlag(MetaDataFlags.Detached),
                    Is.EqualTo(!firstVisible));
                Assert.That(client.MetaData(client.EntMan.GetEntity(secondNet)).Flags.HasFlag(MetaDataFlags.Detached),
                    Is.EqualTo(firstVisible));
            });
        }

        await Swap(false);
        await Swap(true);

        await server.WaitPost(() => server.System<SharedVisibilitySystem>().SetLayer(first, 2));
        await RunTicksSync(server, client, 20);
        await client.WaitAssertion(() => Assert.That(
            client.MetaData(client.EntMan.GetEntity(firstNet)).Flags.HasFlag(MetaDataFlags.Detached), Is.True));
        await server.WaitPost(() =>
        {
            server.System<MetaDataSystem>().SetEntityName(first, "changed-while-hidden");
            server.System<SharedVisibilitySystem>().SetLayer(first, 0);
        });
        await RunTicksSync(server, client, 20);
        await client.WaitAssertion(() =>
        {
            var metadata = client.MetaData(client.EntMan.GetEntity(firstNet));
            Assert.That(metadata.Flags.HasFlag(MetaDataFlags.Detached), Is.False);
            Assert.That(metadata.EntityName, Is.EqualTo("changed-while-hidden"));
        });
    }
}
