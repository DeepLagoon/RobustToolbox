using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.Diagnostics;
using Robust.Shared.Network;

namespace Robust.UnitTesting.Server;

[TestFixture]
public sealed class ActivityRecorderTest
{
    private string _root = default!;
    private readonly Guid _target = Guid.NewGuid();

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory().FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, true);

    private static byte[] ReadActive(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }

    [Test]
    public void PublishBeforeDispatchAndKeepFailuresSeparate()
    {
        using var buffer = new ActivityRecorder(_root) { Round = 42 };
        buffer.Configure(new Dictionary<Guid, long> { [_target] = 0 });
        Assert.That(buffer.Begin(Guid.NewGuid(), typeof(string), 1), Is.Zero);
        var seq = buffer.Begin(_target, typeof(string), 81);
        var pending = ReadActive(buffer.Path);
        const int offset = ActivityRecorder.Header;
        Assert.That(seq, Is.EqualTo(1));
        Assert.That(BitConverter.ToInt64(pending, offset), Is.EqualTo(seq));
        Assert.That(BitConverter.ToInt32(pending, offset + 36), Is.EqualTo(42));
        Assert.That(BitConverter.ToInt64(pending, offset + 40), Is.Zero);
        Assert.That(new Guid(pending.AsSpan(offset + 16, 16)), Is.EqualTo(_target));
        buffer.End(seq, 3);
        var done = ReadActive(buffer.Path);
        Assert.That(done[offset + 40], Is.EqualTo(3));
        Assert.That(BitConverter.ToInt64(done, 40), Is.EqualTo(1));
        Assert.That(Encoding.ASCII.GetString(done, offset + ActivityRecorder.Normal * ActivityRecorder.Width + 56, 14),
            Is.EqualTo("handler_failed"));
    }

    [Test]
    public void OverflowDoesNotEvictPriorityOrCorruptReusedSlot()
    {
        using var buffer = new ActivityRecorder(_root);
        buffer.Configure(new Dictionary<Guid, long> { [_target] = 0 });
        buffer.Event(_target, "connected", 4);
        for (var i = 0; i <= ActivityRecorder.Normal; i++)
            buffer.Begin(_target, typeof(int), 16);
        buffer.End(1, 3);
        var data = ReadActive(buffer.Path);
        Assert.That(BitConverter.ToInt64(data, 48), Is.EqualTo(1));
        Assert.That(BitConverter.ToInt64(data, 40), Is.EqualTo(1));
        Assert.That(data[ActivityRecorder.Header + 40], Is.Zero);
        Assert.That(data[ActivityRecorder.Header + ActivityRecorder.Normal * ActivityRecorder.Width + 40], Is.EqualTo(4));
    }

    [Test]
    public void RemovalExpiryAndShutdown()
    {
        using var buffer = new ActivityRecorder(_root);
        buffer.Configure(new Dictionary<Guid, long> { [_target] = 1 });
        Assert.That(buffer.Begin(_target, typeof(int), 4), Is.Zero);
        buffer.Configure(new Dictionary<Guid, long> { [_target] = 0 });
        buffer.Configure(new Dictionary<Guid, long>());
        Assert.That(buffer.Begin(_target, typeof(int), 4), Is.Zero);
        buffer.Dispose();
        Assert.That(BitConverter.ToInt64(File.ReadAllBytes(buffer.Path), 56), Is.Positive);
        Assert.That(buffer.Begin(_target, typeof(int), 4), Is.Zero);
    }

    [Test]
    public async Task ServerReadsOnlySelectedUsersAndDetaches()
    {
        var net = new NetManager();
        File.WriteAllText(Path.Combine(_root, "control-observation.json"),
            JsonSerializer.Serialize(new Dictionary<Guid, long> { [_target] = 0 }));
        using var monitor = new ServerActivityMonitor(net, _root);
        for (var i = 0; i < 200 && net.InboundObserver == null; i++)
        {
            await Task.Delay(10);
            monitor.Update(10);
        }
        Assert.That(net.InboundObserver, Is.Not.Null);
        Assert.That(net.InboundObserver!.Begin(_target, typeof(int), 1), Is.Positive);
        Assert.That(net.InboundObserver.Begin(Guid.NewGuid(), typeof(int), 1), Is.Zero);
        monitor.Dispose();
        Assert.That(net.InboundObserver, Is.Null);
    }
}
