using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Robust.UnitTesting.Server.GameStates;

[TestFixture]
public sealed class PvsDeletionHistoryTests
{
    [Test]
    public void FullResyncIncludesRetainedTickZeroDeletions()
    {
        var history = new PvsDeletionHistory();
        history.Add(new NetEntity(1), GameTick.Zero);
        var packet = new List<NetEntity>();
        history.CopySince(GameTick.Zero, packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 1 }));
    }

    [TestCase(0u, new[] { 1, 2, 3, 4 })]
    [TestCase(9u, new[] { 1, 2, 3, 4 })]
    [TestCase(10u, new[] { 3, 4 })]
    [TestCase(11u, new[] { 4 })]
    [TestCase(12u, new int[0])]
    [TestCase(uint.MaxValue, new int[0])]
    public void AckBoundaryExcludesOnlyAlreadyAcknowledgedDeletions(uint ack, int[] expected)
    {
        var history = new PvsDeletionHistory();
        history.Add(new NetEntity(1), new GameTick(10));
        history.Add(new NetEntity(2), new GameTick(10));
        history.Add(new NetEntity(3), new GameTick(11));
        history.Add(new NetEntity(4), new GameTick(12));
        var packet = new List<NetEntity>();
        history.CopySince(new GameTick(ack), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(expected));
        Assert.That(history.Count, Is.EqualTo(4));
    }

    [Test]
    public void StalledSessionDoesNotInflateOtherClientsPackets()
    {
        var history = new PvsDeletionHistory();
        for (var i = 1; i <= 150000; i++)
            history.Add(new NetEntity(i), new GameTick((uint)i));
        var stalled = new List<NetEntity>();
        history.CopySince(GameTick.Zero, stalled);
        Assert.That(stalled, Has.Count.EqualTo(150000));
        // Exercise parallel readers with separate session-owned buffers, as in SerializeStates.
        System.Threading.Tasks.Parallel.For(0, 100, _ =>
        {
            var healthy = new List<NetEntity>();
            history.CopySince(new GameTick(149998), healthy);
            Assert.That(healthy.Select(x => x.Id), Is.EqualTo(new[] { 149999, 150000 }));
        });
        Assert.That(stalled, Has.Count.EqualTo(150000));
        Assert.That(history.Count, Is.EqualTo(150000), "Reading a healthy client's delta must not discard another client's history.");
    }

    [Test]
    public void LostPacketIsResentUntilAckAdvances()
    {
        var history = new PvsDeletionHistory();
        history.Add(new NetEntity(1), new GameTick(11));
        history.Add(new NetEntity(2), new GameTick(12));
        var packet = new List<NetEntity>();
        history.CopySince(new GameTick(10), packet);
        var firstPacket = packet.ToArray();
        history.Add(new NetEntity(3), new GameTick(13));
        history.CopySince(new GameTick(10), packet);
        Assert.That(packet, Does.Contain(firstPacket[0]).And.Contain(firstPacket[1]));
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 1, 2, 3 }));
        history.CopySince(new GameTick(12), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 3 }));
        Assert.That(history.Count, Is.EqualTo(3));
    }

    [Test]
    public void FullResyncUsesZeroBaselineAndReusedBufferDropsStaleEntries()
    {
        var history = new PvsDeletionHistory();
        history.Add(new NetEntity(1), new GameTick(10));
        history.Add(new NetEntity(2), new GameTick(20));
        var packet = new List<NetEntity>();
        history.CopySince(new GameTick(10), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 2 }));
        history.CopySince(GameTick.Zero, packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 1, 2 }));
        history.CopySince(new GameTick(20), packet);
        Assert.That(packet, Is.Empty);
    }

    [Test]
    public void CullingPreservesTheOldestBaselineAndAllowsCatchup()
    {
        var history = new PvsDeletionHistory();
        for (var i = 1; i <= 20; i++)
            history.Add(new NetEntity(i), new GameTick((uint)i));
        history.CullUntil(new GameTick(5));
        var packet = new List<NetEntity>();
        history.CopySince(new GameTick(5), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(Enumerable.Range(6, 15)));
        history.CopySince(new GameTick(19), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 20 }));
        Assert.That(history.Count, Is.EqualTo(15));
        history.CullUntil(new GameTick(19));
        history.CopySince(new GameTick(19), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 20 }));
        history.CullUntil(GameTick.MaxValue);
        Assert.That(history.Count, Is.Zero);
        history.Add(new NetEntity(21), new GameTick(21));
        history.CopySince(new GameTick(20), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(new[] { 21 }));
    }

    [Test]
    public void CompactionKeepsTickOrderingAndEntityPairs()
    {
        var history = new PvsDeletionHistory();
        for (var i = 1; i <= 10000; i++)
            history.Add(new NetEntity(i), new GameTick((uint)i));
        history.CullUntil(new GameTick(6000));
        history.CullUntil(new GameTick(6001));
        history.Add(new NetEntity(10001), new GameTick(10001));
        var packet = new List<NetEntity>();
        history.CopySince(new GameTick(6001), packet);
        Assert.That(packet.Select(x => x.Id), Is.EqualTo(Enumerable.Range(6002, 4000)));
        Assert.That(history.Count, Is.EqualTo(4000));
    }
}
