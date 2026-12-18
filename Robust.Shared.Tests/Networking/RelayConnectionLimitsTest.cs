using System.Net;
using System.Reflection;
using Lidgren.Network;
using Moq;
using NUnit.Framework;
using Robust.Shared.Configuration;
using Robust.Shared.Log;
using Robust.Shared.Network;

namespace Robust.Shared.Tests.Networking;

[TestFixture]
public sealed class RelayConnectionLimitsTest
{
    private static readonly IPAddress Relay = IPAddress.Parse("194.247.186.245");
    private static readonly IPAddress Ordinary = IPAddress.Parse("192.0.2.10");

    private static NetPeer MakePeer(bool relay = true) => new(new NetPeerConfiguration("relay-limits")
    {
        RelayConnectionLimits = relay ? new NetRelayConnectionLimits([Relay]) : NetRelayConnectionLimits.Empty
    });

    [Test]
    public void ConcurrentCapsAreSeparateAndHaveExactBoundaries()
    {
        var peer = MakePeer();
        peer.m_ipConnectionCounts[Relay] = 99;
        peer.m_ipConnectionCounts[Ordinary] = 7;
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 1, out _), Is.True);
        peer.m_ipConnectionCounts[Relay] = 100;
        peer.m_ipConnectionCounts[Ordinary] = 8;
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out var relayReason), Is.False);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 1, out var ordinaryReason), Is.False);
        Assert.That(relayReason, Is.EqualTo("Too many connections from your network"));
        Assert.That(ordinaryReason, Is.EqualTo(relayReason));
    }

    [Test]
    public void RapidCapsAndDebtAreSeparate()
    {
        var peer = MakePeer();
        for (var i = 0; i < 200; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.True, $"relay attempt {i + 1}");
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out var reason), Is.False);
        Assert.That(reason, Is.Not.Null);
        for (var i = 0; i < 1000; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 2, out reason), Is.False);
        Assert.That(reason, Is.Null, "Only the first refusal per window sends a diagnostic.");
        for (var i = 0; i < 3; i++)
            Assert.That(peer.CheckIpConnectionLimits(Ordinary, 1, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 1, out _), Is.False);
        for (var i = 0; i < 100; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 61, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 61, out _), Is.False);
    }

    [Test]
    public void EmptyListUsesOrdinaryCapsEvenForFormerRelayAddress()
    {
        var peer = MakePeer(false);
        for (var i = 0; i < 3; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.False);
        peer.m_ipConnectionCounts[Relay] = 8;
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out var reason), Is.False);
        Assert.That(reason, Is.EqualTo("Too many connections from your network"));
    }

    [Test]
    public void IndependentDecayWindowsAndAmounts()
    {
        var peer = MakePeer();
        peer.Configuration.RapidConnectionWindow = 10;
        for (var i = 0; i < 200; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.True);
        for (var i = 0; i < 3; i++)
            Assert.That(peer.CheckIpConnectionLimits(Ordinary, 1, out _), Is.True);
        peer.DecayIpConnectionAttempts(12);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 12, out _), Is.False);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 12, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 12, out _), Is.False);
        peer.DecayIpConnectionAttempts(62);
        for (var i = 0; i < 100; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 62, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 62, out _), Is.False);
        peer.DecayIpConnectionAttempts(183);
        Assert.That(peer.TrackedAttemptAddresses, Is.Zero);
    }

    [Test]
    public void MembershipUpdatesClearOnlyAffectedDebtAndPreserveActiveCounts()
    {
        var peer = MakePeer(false);
        for (var i = 0; i < 3; i++)
        {
            Assert.That(peer.CheckIpConnectionLimits(Relay, 0, out _), Is.True);
            Assert.That(peer.CheckIpConnectionLimits(Ordinary, 0, out _), Is.True);
        }
        peer.m_ipConnectionCounts[Relay] = 30;
        peer.Configuration.RelayConnectionLimits = new NetRelayConnectionLimits([Relay]);
        for (var i = 0; i < 200; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.False);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 1, out _), Is.False);
        peer.Configuration.RelayConnectionLimits = NetRelayConnectionLimits.Empty;
        Assert.That(peer.CheckIpConnectionLimits(Relay, 2, out _), Is.False);
        Assert.That(peer.m_ipConnectionCounts[Relay], Is.EqualTo(30));
        peer.m_ipConnectionCounts.Remove(Relay);
        for (var i = 0; i < 3; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 2, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 2, out _), Is.False);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 2, out _), Is.False);
    }

    [Test]
    public void NumericUpdatesApplyWithoutResettingDebtOrPostponingDecay()
    {
        var peer = MakePeer();
        for (var i = 0; i < 200; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.True);
        peer.Configuration.RelayConnectionLimits = new NetRelayConnectionLimits([Relay], 100, 300, 150);
        for (var i = 0; i < 100; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 40, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 40, out _), Is.False);
        peer.DecayIpConnectionAttempts(62);
        for (var i = 0; i < 150; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 62, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 62, out _), Is.False);
    }

    [TestCase("194.247.186.245")]
    [TestCase("::ffff:194.247.186.245")]
    public void ExactAddressesNormalizeMappedIpv4(string text)
    {
        var limits = new NetRelayConnectionLimits([Relay]);
        Assert.That(limits.Contains(IPAddress.Parse(text)), Is.True);
        Assert.That(limits.Contains(IPAddress.Parse("194.247.186.246")), Is.False);
    }

    [Test]
    public void SnapshotCopiesInputAndIpv6Addresses()
    {
        var address = IPAddress.Parse("fe80::1%12");
        var input = new List<IPAddress> { address };
        var limits = new NetRelayConnectionLimits(input);
        address.ScopeId = 13;
        input.Clear();
        Assert.That(limits.Contains(IPAddress.Parse("fe80::1%12")), Is.True);
        Assert.That(limits.Contains(address), Is.False);
    }

    [Test]
    public void RelaySettingsCannotBeRegisteredByClientOrReplicated()
    {
        CVarDef[] settings = [CVars.NetRelayAddresses, CVars.NetRelayMaxIpConnections,
            CVars.NetRelayMaxRapidConnections, CVars.NetRelayRapidConnectionDecay, CVars.NetRelayRapidConnectionWindow];
        foreach (var setting in settings)
        {
            Assert.That(setting.Flags & CVar.SERVERONLY, Is.EqualTo(CVar.SERVERONLY), setting.Name);
            Assert.That(setting.Flags & (CVar.REPLICATED | CVar.CLIENT), Is.EqualTo(CVar.NONE), setting.Name);
        }
        var client = new ConfigurationManager();
        client.RegisterCVar(CVars.NetRelayAddresses.Name, CVars.NetRelayAddresses.DefaultValue, CVars.NetRelayAddresses.Flags);
        Assert.That(client.IsCVarRegistered(CVars.NetRelayAddresses.Name), Is.False);
    }

    [Test]
    public void ExhaustingRelayQuotaDoesNotBlockOtherIpsOrOtherRelays()
    {
        var secondRelay = IPAddress.Parse("2001:db8::1");
        var neighbor = IPAddress.Parse("194.247.186.246");
        var peer = MakePeer();
        peer.Configuration.RelayConnectionLimits = new NetRelayConnectionLimits([Relay, secondRelay]);
        for (var i = 0; i < 200; i++)
            Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.False);
        Assert.That(peer.CheckIpConnectionLimits(secondRelay, 1, out _), Is.True);
        Assert.That(peer.CheckIpConnectionLimits(Ordinary, 1, out _), Is.True);
        peer.m_ipConnectionCounts[neighbor] = 8;
        Assert.That(peer.CheckIpConnectionLimits(neighbor, 1, out _), Is.False,
            "An adjacent address must not inherit relay limits.");
        Assert.That(peer.CheckIpConnectionLimits(Relay, 1, out _), Is.False);
    }

    [Test]
    public void InvalidRuntimeUpdateRetainsLastValidPolicy()
    {
        var addresses = Relay.ToString();
        var window = 60.0;
        var config = new Mock<IConfigurationManagerInternal>();
        config.Setup(c => c.GetCVar(CVars.NetRelayAddresses)).Returns(() => addresses);
        config.Setup(c => c.GetCVar(CVars.NetRelayMaxIpConnections)).Returns(100);
        config.Setup(c => c.GetCVar(CVars.NetRelayMaxRapidConnections)).Returns(200);
        config.Setup(c => c.GetCVar(CVars.NetRelayRapidConnectionDecay)).Returns(100);
        config.Setup(c => c.GetCVar(CVars.NetRelayRapidConnectionWindow)).Returns(() => window);
        var manager = new NetManager();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(NetManager).GetField("_config", flags)!.SetValue(manager, config.Object);
        typeof(NetManager).GetField("_logger", flags)!.SetValue(manager, Mock.Of<ISawmill>());
        var readPolicy = typeof(NetManager).GetMethod("TryGetRelayConnectionLimits", flags)!;
        object?[] args = [null];
        Assert.That(readPolicy.Invoke(manager, args), Is.True);
        var valid = (NetRelayConnectionLimits)args[0]!;
        Assert.That(valid.Contains(Relay), Is.True);

        addresses += ",bad-address";
        Assert.That(readPolicy.Invoke(manager, args), Is.False);
        Assert.That(args[0], Is.SameAs(valid));
        addresses = Relay.ToString();
        window = double.NaN;
        Assert.That(readPolicy.Invoke(manager, args), Is.False);
        Assert.That(args[0], Is.SameAs(valid));

        window = 60;
        addresses = "";
        Assert.That(readPolicy.Invoke(manager, args), Is.True);
        Assert.That(((NetRelayConnectionLimits)args[0]!).Contains(Relay), Is.False);
    }

    [TestCase(0, 200, 100, 60)]
    [TestCase(100, -1, 100, 60)]
    [TestCase(100, 200, 0, 60)]
    [TestCase(100, 200, 100, 0)]
    [TestCase(100, 200, 100, double.NaN)]
    [TestCase(100, 200, 100, double.PositiveInfinity)]
    public void InvalidNumbersCannotCreatePolicy(int concurrent, int rapid, int decay, double window)
    {
        Assert.That(NetManager.TryParseRelayConnectionLimits(Relay.ToString(), concurrent, rapid, decay, window,
            out _, out _), Is.False);
    }

    [TestCase("example.com")]
    [TestCase("194.247.186.0/24")]
    [TestCase("194.247.186.245:1212")]
    [TestCase("[2001:db8::1]:1212")]
    [TestCase("127.1")]
    [TestCase("2130706433")]
    [TestCase("194.247.186.245,")]
    [TestCase("194.247.186.245,wrong")]
    public void InvalidListDoesNotPartiallyGrantRelayLimits(string text)
    {
        Assert.That(NetManager.TryParseRelayConnectionLimits(text, 100, 200, 100, 60, out var limits, out var error), Is.False);
        Assert.That(error, Is.Not.Empty);
        Assert.That(limits.Contains(Relay), Is.False);
    }

    [TestCase("")]
    [TestCase("  ")]
    [TestCase("194.247.186.245")]
    [TestCase("194.247.186.245, 2001:db8::1,194.247.186.245")]
    public void ParseExactListOrDisableWithEmptyList(string text)
    {
        Assert.That(NetManager.TryParseRelayConnectionLimits(text, 100, 200, 100, 60, out var limits, out var error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(limits.Contains(Relay), Is.EqualTo(!string.IsNullOrWhiteSpace(text)));
        if (text.Contains("2001"))
            Assert.That(limits.Contains(IPAddress.Parse("2001:db8::1")), Is.True);
    }
}
