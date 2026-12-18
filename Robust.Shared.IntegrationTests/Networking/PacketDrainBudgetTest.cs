using System;
using System.Collections;
using System.Reflection;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Profiling;

namespace Robust.UnitTesting.Shared.Networking;

public sealed class PacketDrainBudgetTest
{
    [TestCase(true)]
    [TestCase(false)]
    public void OnePeerCannotRestartTheFrameBudgetAndPriorityRotates(bool countLimited)
    {
        var manager = new NetManager();
        typeof(NetManager).GetProperty(nameof(NetManager.IsServer))!.SetValue(manager, true);
        var config = new Mock<IConfigurationManagerInternal>();
        config.Setup(c => c.GetCVar(CVars.NetDrainMessages)).Returns(countLimited ? 1 : 16);
        config.Setup(c => c.GetCVar(CVars.NetDrainBytes)).Returns(countLimited ? 1024 : 1);
        config.Setup(c => c.GetCVar(CVars.NetDrainMicros)).Returns(100000);
        SetField("_config", config.Object);
        SetField("_logger", Mock.Of<ISawmill>());
        SetField("_prof", new ProfManager());

        var peers = (IList) typeof(NetManager).GetField("_netPeers", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(manager)!;
        var type = typeof(NetManager).GetNestedType("NetPeerData", BindingFlags.NonPublic)!;
        var first = AddPeer();
        var second = AddPeer();

        manager.ProcessPackets();
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(1));
        Assert.That(manager.LastPacketDrain.Remaining, Is.EqualTo(3));
        Assert.That(first.IncomingQueueCount, Is.EqualTo(1));
        Assert.That(second.IncomingQueueCount, Is.EqualTo(2));
        Assert.That(countLimited ? manager.LastPacketDrain.CountLimited : manager.LastPacketDrain.BytesLimited,
            Is.EqualTo(2));

        manager.ProcessPackets();
        Assert.That(manager.LastPacketDrain.Messages, Is.EqualTo(1));
        Assert.That(manager.LastPacketDrain.Remaining, Is.EqualTo(2));
        Assert.That(first.IncomingQueueCount, Is.EqualTo(1));
        Assert.That(second.IncomingQueueCount, Is.EqualTo(1));

        NetPeer AddPeer()
        {
            var peer = new NetPeer(new NetPeerConfiguration("packet-drain"));
            peers.Add(Activator.CreateInstance(type, peer));
            for (var i = 0; i < 2; i++)
                peer.ReleaseMessage(peer.CreateIncomingMessage(NetIncomingMessageType.DebugMessage, "test"));
            return peer;
        }

        void SetField(string name, object value)
        {
            typeof(NetManager).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, value);
        }
    }
}
