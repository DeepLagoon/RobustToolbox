using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsReusedIndexAckTest : RobustIntegrationTest
{
    [Test]
    public async Task OldAckCannotAcknowledgeReplacementAndReplacementReenters()
    {
        await using var pair = await StartConnectedPair(new() { Pool = false }, new() { Pool = false });
        var (client, server) = pair;
        await RunTicksSync(server, client, 10);
        var pvs = server.System<PvsSystem>();
        var entities = server.EntMan;
        ICommonSession session = null!;
        EntityCoordinates near = default, far = default;
        EntityUid original = default, replacement = default;
        NetEntity originalNet = default, replacementNet = default;
        PvsIndex index = default;
        GameTick oldAck = default;
        await server.WaitPost(() =>
        {
            session = server.PlayerMan.Sessions.Single();
            var map = server.System<SharedMapSystem>().CreateMap();
            near = new EntityCoordinates(map, Vector2.Zero);
            far = new EntityCoordinates(map, new(300, 300));
            server.PlayerMan.SetAttachedEntity(session, entities.SpawnEntity(null, near));
            server.PlayerMan.JoinGame(session);
            original = entities.SpawnEntity(null, near);
            originalNet = entities.GetNetEntity(original);
            index = entities.GetComponent<MetaDataComponent>(original).PvsData;
        });
        await RunTicksSync(server, client, 18);
        await client.WaitAssertion(() => Assert.That(client.EntMan.TryGetEntity(originalNet, out _), Is.True));
        await server.WaitPost(() =>
        {
            oldAck = pvs.PlayerData[session].DataMemory.GetRef(index.Index).EntityLastAcked;
            Assert.That(oldAck.Value, Is.GreaterThan(0));
            entities.DeleteEntity(original);
        });
        await RunTicksSync(server, client, 3 * (pvs.ForceAckThreshold + 1) + 2);
        await server.WaitPost(() =>
        {
            replacement = entities.SpawnEntity(null, far);
            replacementNet = entities.GetNetEntity(replacement);
            Assert.That(entities.GetComponent<MetaDataComponent>(replacement).PvsData, Is.EqualTo(index));
            Assert.That(pvs.PlayerData[session].LastReceivedAck.Value, Is.GreaterThan(oldAck.Value));
            Assert.That(pvs.PlayerData[session].DataMemory.GetRef(index.Index).LastSeen, Is.EqualTo(GameTick.Zero));
        });
        await client.WaitPost(() =>
        {
            Assert.That(client.EntMan.TryGetEntity(originalNet, out _), Is.False);
            client.ResolveDependency<IClientNetManager>().ClientSendMessage(new MsgStateAck { Sequence = oldAck });
        });
        await RunTicksSync(server, client, 4);
        await server.WaitPost(() =>
        {
            Assert.That(pvs.PlayerData[session].DataMemory.GetRef(index.Index).EntityLastAcked, Is.EqualTo(GameTick.Zero));
            server.System<SharedTransformSystem>().SetCoordinates(replacement, near);
        });
        await RunTicksSync(server, client, 8);
        await AssertVisible(true);
        await server.WaitPost(() => server.System<SharedTransformSystem>().SetCoordinates(replacement, far));
        await RunTicksSync(server, client, 8);
        await AssertVisible(false);
        await server.WaitPost(() => server.System<SharedTransformSystem>().SetCoordinates(replacement, near));
        await RunTicksSync(server, client, 8);
        await AssertVisible(true);

        Task AssertVisible(bool visible) => client.WaitAssertion(() =>
        {
            Assert.That(client.EntMan.TryGetEntity(replacementNet, out var uid), Is.True);
            var detached = client.EntMan.GetComponent<MetaDataComponent>(uid!.Value).Flags.HasFlag(MetaDataFlags.Detached);
            Assert.That(detached, Is.EqualTo(!visible));
        });
    }
}
