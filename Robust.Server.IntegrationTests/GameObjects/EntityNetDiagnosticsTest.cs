using Moq;
using NUnit.Framework;
using Robust.Server.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Robust.Server.IntegrationTests.GameObjects;

public sealed class EntityNetDiagnosticsTest
{
    [Test]
    public void SeparatesAgeAndDepthAtStartFromInDrainArrivals()
    {
        var timing = new EntityNetDiagnostics(1);
        var later = new MsgEntity { SourceTick = new GameTick(10) };
        var earlier = new MsgEntity { SourceTick = new GameTick(9) };
        var sameTick = new MsgEntity { SourceTick = new GameTick(10) };
        timing.Enqueued(later, new GameTick(8), 4);
        timing.Enqueued(earlier, new GameTick(9), 10);
        timing.RecordTransport(6, 40);
        timing.BeginDrain(3, 25, 100);
        timing.Dequeued(earlier, 26, 30);
        timing.RecordDispatch(typeof(MsgEntity), 5, EntityNetDiagnostics.Outcome.Processed);
        timing.Enqueued(sameTick, new GameTick(10), 35);
        timing.Dequeued(later, 36, 39);
        timing.RecordDispatch(typeof(MsgEntity), 2, EntityNetDiagnostics.Outcome.Dropped);
        timing.Dequeued(sameTick, 50, 52);
        timing.RecordDispatch(typeof(MsgEntity), 12, EntityNetDiagnostics.Outcome.Processed);
        timing.EndDrain(new GameTick(10), 1, 70, 125);

        var result = timing.LastSample;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ready - result.ReadyAdded, Is.EqualTo(2));
            Assert.That(result.Future, Is.EqualTo(1));
            Assert.That(result.FutureRemaining, Is.EqualTo(1));
            Assert.That(result.Oldest, Is.EqualTo(21));
            Assert.That(result.Wait, Is.EqualTo(72));
            Assert.That(result.ReadyDelay, Is.EqualTo(17));
            Assert.That(result.Transport, Is.EqualTo(6));
            Assert.That(result.TransportPause, Is.EqualTo(40));
            Assert.That(result.DrainPause, Is.EqualTo(25));
            Assert.That(result.Processed, Is.EqualTo(2));
            Assert.That(result.Dropped, Is.EqualTo(1));
            Assert.That(timing.ObserveHandlers(typeof(MsgEntity), EntityNetDiagnostics.Stage.Ordinary), Is.Null);
        }
    }

    [Test]
    public void PeakKeepsItsOwnRowsAndOutputAndTrackingAreBounded()
    {
        var log = new Mock<ISawmill>();
        log.Setup(l => l.IsLogLevelEnabled(It.IsAny<LogLevel>())).Returns(true);
        var warnings = new List<string>();
        var summaries = new List<string>();
        log.Setup(l => l.Warning(It.IsAny<string>())).Callback(warnings.Add);
        log.Setup(l => l.Info(It.IsAny<string>())).Callback(summaries.Add);

        var timing = new EntityNetDiagnostics(2);
        var untracked = new MsgEntity();
        for (var i = 0; i < EntityNetDiagnostics.TimestampLimit; i++)
            timing.Enqueued(new MsgEntity(), GameTick.First, i + 1);
        timing.Enqueued(untracked, GameTick.First, 1);

        var first = Stopwatch.Frequency;
        timing.BeginDrain(1, first, 0);
        timing.Dequeued(untracked, first + 1, first + 2);
        foreach (var element in new[] { typeof(int), typeof(string), typeof(double) })
        {
            for (var rank = 1; rank <= 24; rank++)
                timing.RecordDispatch(element.MakeArrayType(rank), rank, EntityNetDiagnostics.Outcome.Processed);
        }
        // Distinct handler keys span both stages even when the underlying method is the same.
        for (var i = 1; i <= 32; i++)
        {
            var type = typeof(int).MakeArrayType(i);
            timing.ObserveHandlers(type, EntityNetDiagnostics.Stage.Ordinary)!(Handler, i);
            timing.ObserveHandlers(type, EntityNetDiagnostics.Stage.Session)!(Handler, i);
        }
        timing.ObserveHandlers(typeof(string), EntityNetDiagnostics.Stage.Session)!(Handler, Stopwatch.Frequency / 2);
        var gcPause = TimeSpan.FromMilliseconds(20).Ticks;
        timing.EndDrain(new GameTick(4), 0, first + Stopwatch.Frequency, gcPause);
        Assert.That(timing.LastSample.UnknownWaits, Is.EqualTo(1));

        timing.BeginDrain(0, first + Stopwatch.Frequency * 2, gcPause);
        timing.ObserveHandlers(typeof(string), EntityNetDiagnostics.Stage.Ordinary)!(OtherHandler, 10);
        timing.EndDrain(new GameTick(5), 0, first + Stopwatch.Frequency * 2 + Stopwatch.Frequency / 10, gcPause);
        timing.Flush(log.Object, first + Stopwatch.Frequency * 2);
        Assert.That(warnings, Is.Empty);

        timing.Flush(log.Object, first + Stopwatch.Frequency * 15);
        timing.Flush(log.Object, first + Stopwatch.Frequency * 60);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warnings, Has.Count.EqualTo(1));
            Assert.That(warnings.Single(), Does.Contain("tick=4 peaks=2")
                .And.Contain("drain_gc_pause_ms=20.000")
                .And.Contain("type_rows=64 type_overflow_calls=8")
                .And.Contain("handler_rows=64 handler_overflow_calls=1")
                .And.Contain("handler_slowest=System.String/Session/").And.Contain("handler_slowest_ms=500.000")
                .And.Contain(".Handler").And.Not.Contain("OtherHandler").And.Not.Contain("handler9="));
            Assert.That(summaries, Has.Count.EqualTo(1));
            Assert.That(summaries.Single(), Does.Contain("handler_rows=64 handler_overflow_calls=2")
                .And.Contain("wait_unknown=1"));
        }
    }

    private static void Handler() {}
    private static void OtherHandler() {}
}
