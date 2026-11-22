using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Player;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsViewerDataTests : RobustIntegrationTest
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task ViewerInputsRefreshAndReuseStorageWithOrWithoutCulling(bool culling)
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;
        await RunTicksSync(server, client, 5);
        EntityUid owner = default, remote = default;
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            server.ResolveDependency<IConfigurationManager>().SetCVar(CVars.NetPVS, culling);
            var session = server.PlayerMan.Sessions.Single();
            var map = em.System<SharedMapSystem>().CreateMap(out _);
            var otherMap = em.System<SharedMapSystem>().CreateMap(out _);
            owner = em.SpawnEntity(null, new EntityCoordinates(map, new Vector2(10, 20)));
            remote = em.SpawnEntity(null, new EntityCoordinates(otherMap, new Vector2(30, 40)));
            em.AddComponent<EyeComponent>(owner);
            em.AddComponent<EyeComponent>(remote);
            var eyes = em.System<SharedEyeSystem>();
            eyes.SetOffset(owner, new Vector2(2, 3));
            eyes.SetPvsScale(owner, .5f);
            eyes.SetVisibilityMask(owner, 2);
            eyes.SetVisibilityMask(remote, 4);
            server.PlayerMan.SetAttachedEntity(session, owner);
            server.PlayerMan.JoinGame(session);
            em.System<ViewSubscriberSystem>().AddViewSubscriber(remote, session);
        });
        await RunTicksSync(server, client, 5);
        await server.WaitPost(() =>
        {
            var em = server.EntMan;
            var session = server.PlayerMan.Sessions.Single();
            var pvs = em.System<PvsSystem>();
            var data = pvs.PlayerData[session];
            Assert.That(data.ViewerData, Has.Length.EqualTo(2));
            Assert.That(data.Viewers[0].Owner, Is.EqualTo(owner));
            Assert.That(data.ViewerData[0].Coordinates.Position, Is.EqualTo(new Vector2(12, 23)));
            Assert.That(data.ViewerData[0].Scale, Is.EqualTo(.5f));
            Assert.That(data.ViewerData[0].Map, Is.Not.EqualTo(data.ViewerData[1].Map));
            Assert.That(data.ViewerMask, Is.EqualTo(7));
            var storage = data.ViewerData;
            var previousRange = data.ViewerData[0].Range;
            var eyes = em.System<SharedEyeSystem>();
            eyes.SetOffset(owner, new Vector2(5, 6));
            eyes.SetPvsScale(owner, 2);
            eyes.SetVisibilityMask(owner, 8);
            em.System<SharedTransformSystem>().SetLocalPosition(owner, new Vector2(11, 22));
            pvs.PrepareSessionViewData(data);
            Assert.That(data.ViewerData, Is.SameAs(storage), "An unchanged eye count must reuse its storage.");
            Assert.That(data.ViewerData[0].Coordinates.Position, Is.EqualTo(new Vector2(16, 28)));
            Assert.That(data.ViewerData[0].Range, Is.EqualTo(previousRange * 4));
            Assert.That(data.ViewerMask, Is.EqualTo(13));
            em.System<ViewSubscriberSystem>().RemoveViewSubscriber(remote, session);
            em.RemoveComponent<EyeComponent>(owner);
            pvs.PrepareSessionViewData(data);
            Assert.That(data.ViewerData, Has.Length.EqualTo(1));
            Assert.That(data.ViewerData[0].Coordinates.Position, Is.EqualTo(new Vector2(11, 22)));
            Assert.That(data.ViewerData[0].Scale, Is.EqualTo(1));
            Assert.That(data.ViewerMask, Is.EqualTo(EyeComponent.DefaultVisibilityMask));
            server.PlayerMan.SetAttachedEntity(session, null);
            pvs.PrepareSessionViewData(data);
            Assert.That(data.ViewerData, Is.Empty);
            Assert.That(data.ViewerMask, Is.EqualTo(EyeComponent.DefaultVisibilityMask));
        });
        await RunTicksSync(server, client, 2);
    }
}
