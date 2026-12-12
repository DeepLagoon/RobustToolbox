using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Shared.GameState;

[TestFixture]
public sealed class PvsSendWorkersTests : RobustIntegrationTest
{
    [TestCase(true, 4)]
    [TestCase(false, 4)]
    [TestCase(true, 1)]
    [TestCase(false, 1)]
    public async Task EverySessionIsServicedAcrossConsecutiveTicks(bool asynchronous, int workers)
    {
        using var server = StartServer(new ServerIntegrationOptions { Pool = false });
        await server.WaitIdleAsync();
        var sessions = await server.AddDummySessions(65);
        await server.WaitPost(() =>
        {
            server.CfgMan.SetCVar(CVars.NetPVS, true);
            server.CfgMan.SetCVar(CVars.NetPvsAsync, asynchronous);
            server.CfgMan.SetCVar(CVars.ThreadParallelCount, workers);
            foreach (var session in sessions)
                server.PlayerMan.JoinGame(session);
        });

        for (var i = 0; i < 3; i++)
        {
            await server.WaitRunTicks(1);
            await server.WaitAssertion(() =>
            {
                var pvs = server.System<PvsSystem>();
                pvs.ProcessDisconnections();
                var tick = server.ResolveDependency<IGameTiming>().CurTick;
                foreach (var session in sessions)
                    Assert.That(pvs.PlayerData[session].LastReceivedAck, Is.GreaterThanOrEqualTo(tick - 1));
            });
        }
    }
}
