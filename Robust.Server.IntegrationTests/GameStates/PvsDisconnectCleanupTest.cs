using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Utility;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsDisconnectCleanupTest : RobustIntegrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task DisconnectedSessionReleasesStorageAndLeavesNoPendingReference(bool asyncPvs)
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        ICommonSession session = null!;
        ResizableMemoryRegion<PvsData> memory = null!;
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
            Assert.Throws<IndexOutOfRangeException>(() => { memory.GetRef(0).LastSeen = default; });
            var pending = (List<ICommonSession>)typeof(PvsSystem)
                .GetField("_disconnected", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(pvs)!;
            Assert.That(pending, Is.Empty, "PVS must not retain disconnected sessions between frames.");
            pvs.ProcessDisconnections();
            Assert.That(pending, Is.Empty);
        });
    }
}
