using System.Collections;
using System.Reflection;
using Lidgren.Network;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.IoC;
using Robust.Shared.Network;

namespace Robust.UnitTesting.Shared.Networking;

public sealed class FragmentPacingConfigurationTest : RobustIntegrationTest
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task ServerSwitchAffectsNewAndExistingPeersOnly(bool isServer)
    {
        using IntegrationInstance instance = isServer
            ? StartServer(new ServerIntegrationOptions { Pool = false })
            : StartClient(new ClientIntegrationOptions { Pool = false });
        await instance.WaitIdleAsync();
        await instance.WaitPost(() =>
        {
            if (isServer)
                instance.CfgMan.SetCVar(CVars.NetUnreliableFragmentPacing, true);
            var manager = new NetManager();
            IoCManager.InjectDependencies(manager);
            ((IPostInjectInit) manager).PostInject();
            manager.Initialize(isServer);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var peers = (IList) typeof(NetManager).GetField("_netPeers", flags)!.GetValue(manager)!;
            var peerType = typeof(NetManager).GetNestedType("NetPeerData", BindingFlags.NonPublic)!;
            var getConfig = typeof(NetManager).GetMethod("_getBaseNetPeerConfig", flags)!
                .CreateDelegate<Func<NetPeerConfiguration>>(manager);
            try
            {
                var peer = new NetPeer(getConfig());
                peers.Add(Activator.CreateInstance(peerType, peer));
                Assert.That(peer.Configuration.EnableUnreliableFragmentPacing, Is.EqualTo(isServer));

                if (!isServer)
                    return;

                instance.CfgMan.SetCVar(CVars.NetUnreliableFragmentPacing, false);
                Assert.That(peer.Configuration.EnableUnreliableFragmentPacing, Is.False);
                Assert.That(getConfig().EnableUnreliableFragmentPacing, Is.False);
                instance.CfgMan.SetCVar(CVars.NetUnreliableFragmentPacing, true);
                Assert.That(peer.Configuration.EnableUnreliableFragmentPacing, Is.EqualTo(isServer));
            }
            finally
            {
                peers.Clear();
                manager.Shutdown("test complete");
            }
        });
    }
}
