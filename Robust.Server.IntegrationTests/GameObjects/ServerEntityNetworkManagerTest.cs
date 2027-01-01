using Moq;
using NUnit.Framework;
using Robust.Client.GameStates;
using Robust.Server.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using RobustIntegrationTest = Robust.UnitTesting.RobustIntegrationTest;

namespace Robust.Server.IntegrationTests.GameObjects
{
    internal sealed class ServerEntityNetworkManagerTest : RobustIntegrationTest
    {
        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public async Task EntityMessagesRequireReadySessionOnCurrentChannel(int diagnosticsLevel)
        {
            var server = StartServer(new ServerIntegrationOptions
            {
                Pool = false,
                CVarOverrides = { [EntityNetDiagnostics.LevelCVar.Name] = diagnosticsLevel.ToString() },
            });
            await server.WaitIdleAsync();

            var players = server.PlayerMan;
            var net = (IClientNetManager) server.NetMan;
            var entityNet = server.ResolveDependency<IServerEntityNetworkManager>();
            var userId = new NetUserId(Guid.NewGuid());
            var firstChannel = CreateChannel();
            var nextChannel = CreateChannel();
            var received = new List<object>();
            entityNet.ReceivedSystemMessage += (_, message) => received.Add(message);

            await server.WaitPost(() =>
            {
                Send(firstChannel, 100);
                var session = players.CreateAndAddSession(firstChannel);
                Send(firstChannel, 101);
                Send(firstChannel, 0);
                players.SetStatus(session, SessionStatus.Connected);
            });
            await server.WaitRunTicks(1);

            await server.WaitPost(() =>
            {
                Assert.That(received, Is.Empty);
                Send(firstChannel, 102);
                players.GetSessionById(userId).Channel = nextChannel;
                Send(firstChannel, 103);
                Send(nextChannel, 0);
                // 299 acknowledges contiguous sequences across input and reliable streams.
                // Replacing a channel starts a new stream even when the session is retained.
                Send(nextChannel, 1);
                Send(nextChannel, 2);
                Send(nextChannel, 1); // stale duplicate
            });
            await server.WaitRunTicks(1);

            await server.WaitPost(() =>
            {
                Assert.That(received.OfType<TestEntityEvent>().Count(), Is.EqualTo(3));
                Assert.That(received.OfType<EntitySessionMessage<TestEntityEvent>>().Count(), Is.EqualTo(3));
                Assert.That(entityNet.GetLastMessageSequence(players.GetSessionById(userId)), Is.EqualTo(2));
                var timing = ((ServerEntityManager) entityNet).EntityNetTiming;
                if (diagnosticsLevel == 0)
                    Assert.That(timing, Is.Null);
                else
                {
                    Assert.That(timing!.Level, Is.EqualTo(diagnosticsLevel));
                    Assert.That(timing.LastSample.Ready, Is.EqualTo(4));
                    Assert.That(timing.LastSample.Processed, Is.EqualTo(3));
                    Assert.That(timing.LastSample.Dropped, Is.EqualTo(1));
                    Assert.That(timing.LastSample.Future, Is.Zero);
                    server.ResolveDependency<IConfigurationManager>().SetCVar(EntityNetDiagnostics.LevelCVar, 0);
                }
            });
            await server.WaitRunTicks(1);
            await server.WaitPost(() => Assert.That(((ServerEntityManager) entityNet).EntityNetTiming, Is.Null));

            INetChannel CreateChannel()
            {
                var channel = new Mock<INetChannel>();
                channel.SetupGet(c => c.UserId).Returns(userId);
                channel.SetupGet(c => c.UserName).Returns("EntityMessageTest");
                channel.SetupGet(c => c.IsConnected).Returns(true);
                return channel.Object;
            }

            void Send(INetChannel channel, uint sequence)
            {
                net.DispatchLocalNetMessage(new MsgEntity
                {
                    MsgChannel = channel,
                    Type = EntityMessageType.SystemMessage,
                    SystemMessage = new TestEntityEvent(),
                    Sequence = sequence,
                });
            }
        }

        [TestCase(0)]
        [TestCase(2)]
        public async Task ReconnectDropsOnlyOldChannelsBeforeDispatch(int diagnosticsLevel)
        {
            using var server = StartServer(new ServerIntegrationOptions
            {
                Pool = false,
                CVarOverrides = { [EntityNetDiagnostics.LevelCVar.Name] = diagnosticsLevel.ToString() },
            });
            await server.WaitIdleAsync();
            var players = (Robust.Server.Player.PlayerManager) server.PlayerMan;
            var net = (IClientNetManager) server.NetMan;
            var manager = (ServerEntityManager) server.ResolveDependency<IServerEntityNetworkManager>();
            var received = new List<TestEntityEvent>();
            var expected = new List<TestEntityEvent>();
            manager.ReceivedSystemMessage += (_, message) =>
            {
                if (message is TestEntityEvent ev)
                    received.Add(ev);
            };

            INetChannel Join(NetUserId id, string name)
            {
                var channel = new Mock<INetChannel>();
                channel.SetupGet(c => c.UserId).Returns(id);
                channel.SetupGet(c => c.UserName).Returns(name);
                channel.SetupGet(c => c.IsConnected).Returns(true);
                var session = players.CreateAndAddSession(channel.Object);
                players.SetStatus(session, SessionStatus.Connected);
                return channel.Object;
            }

            TestEntityEvent Send(INetChannel channel, uint sequence, GameTick tick)
            {
                var ev = new TestEntityEvent();
                net.DispatchLocalNetMessage(new MsgEntity
                {
                    MsgChannel = channel,
                    Type = EntityMessageType.SystemMessage,
                    SystemMessage = ev,
                    Sequence = sequence,
                    SourceTick = tick,
                });
                return ev;
            }

            await server.WaitPost(() =>
            {
                var now = server.Timing.CurTick;
                var first = Join(new NetUserId(Guid.NewGuid()), "First");
                var second = Join(new NetUserId(Guid.NewGuid()), "Second");
                var other = Join(new NetUserId(Guid.NewGuid()), "Other");
                Send(first, 1, now + 8);
                expected.Add(Send(other, 0, now));
                Send(second, 1, now);
                expected.Add(Send(other, 0, now));
                Send(second, 2, now + 8);

                players.EndSession(first.UserId);
                players.EndSession(second.UserId);
                var replacement = Join(first.UserId, first.UserName);
                expected.Add(Send(replacement, 1, now));
                Send(first, 2, now);
                expected.Add(Send(other, 1, now + 3));
            });

            await server.WaitRunTicks(1);
            await server.WaitAssertion(() =>
            {
                Assert.That(received, Is.EqualTo(expected.Take(3)));
                if (diagnosticsLevel != 0)
                {
                    var sample = manager.EntityNetTiming!.LastSample;
                    Assert.That(sample.Dropped, Is.Zero);
                    Assert.That(sample.FutureRemaining, Is.EqualTo(1));
                }
            });
            await server.WaitRunTicks(10);
            Assert.That(received, Is.EqualTo(expected));
        }

        [Test]
        public void RemovingQueuedCommandsPreservesHeapOrderAndAllowsReuse()
        {
            var random = new Random(73);
            var queue = new PriorityQueue<int>();
            foreach (var divisor in new[] { 2000, 3, 2, 1, 5 })
            {
                var values = Enumerable.Range(1, 1024).OrderBy(_ => random.Next()).ToArray();
                foreach (var value in values)
                    queue.Add(value);

                queue.RemoveWhere(value => value % divisor == 0);
                var expected = values.Where(value => value % divisor != 0).OrderDescending().ToArray();
                Assert.That(queue.Count, Is.EqualTo(expected.Length));
                Assert.That(expected.Select(_ => queue.Take()).ToArray(), Is.EqualTo(expected));
                Assert.That(queue.Count, Is.Zero);
            }
        }


        private sealed class TestEntityEvent : EntityEventArgs;

        [Test]
        public void CommandSchedulingBoundsFutureTicksWithoutRejectingLateInputs()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var now = new GameTick(10000);
            Assert.That(state.TrySchedule(new GameTick(uint.MaxValue), now, 30), Is.False);
            Assert.That(state.PendingCommands, Is.Zero);
            Assert.That(state.TrySchedule(new GameTick(10900), now, 30), Is.True);
            Assert.That(state.TrySchedule(GameTick.Zero, now, 30), Is.True);
            Assert.That(state.TrySchedule(now, now, 30, maxQueued: 2), Is.False);
            Assert.That(state.PendingCommands, Is.EqualTo(2));
            state.PendingCommands--;
            Assert.That(state.TrySchedule(now, now, 30, maxQueued: 2), Is.True);
            state.PendingCommands = 4096;
            Assert.That(state.TrySchedule(now, now, 30), Is.False);
            state.PendingCommands--;
            Assert.That(state.TrySchedule(now, now, 30), Is.True);
        }

        [Test]
        public void TestMessageSort()
        {
            var tickA = new GameTick(5);
            var tickB = new GameTick(3);
            var channel = new Mock<INetChannel>().Object;
            var msgA = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 10};
            var msgB = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 13};
            var msgC = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 12};
            var msgD = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickA, Sequence = 14};
            var msgE = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickB, Sequence = 7};
            var msgF = new MsgEntity() {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = tickB, Sequence = 4};

            var pq = new PriorityQueue<(ulong, MsgEntity)>(new ServerEntityManager.MessageSequenceComparer())
            {
                (1, msgA),
                (2, msgB),
                (3, msgC),
                (4, msgD),
                (5, msgE),
                (6, msgF)
            };


            Assert.That(pq.Take().Item2, Is.EqualTo(msgF));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgE));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgA));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgC));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgB));
            Assert.That(pq.Take().Item2, Is.EqualTo(msgD));
        }

        /// <summary>
        /// Non-predicted messages share sequence 0, so same-tick ones must keep their arrival order.
        /// </summary>
        [Test]
        public void TestUnsequencedMessagesKeepArrivalOrder()
        {
            var channel = new Mock<INetChannel>().Object;
            var pq = new PriorityQueue<(ulong, MsgEntity)>(new ServerEntityManager.MessageSequenceComparer());
            var msgs = new MsgEntity[64];

            for (var i = 0; i < msgs.Length; i++)
            {
                msgs[i] = new MsgEntity {MsgChannel = channel, Type = EntityMessageType.SystemMessage, SourceTick = new GameTick(5)};
                pq.Add(((ulong) i + 1, msgs[i]));
            }

            foreach (var msg in msgs)
            {
                Assert.That(pq.Take().Item2, Is.EqualTo(msg));
            }
        }

        [Test]
        public void TestSequencedMessagesDoNotMoveBackwardsInTime()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var channel = new Mock<INetChannel>().Object;
            var function = new KeyFunctionId(0);
            var down = new MsgEntity()
            {
                MsgChannel = channel,
                Type = EntityMessageType.SystemMessage,
                SystemMessage = new FullInputCmdMessage(
                    new GameTick(120),
                    0,
                    function,
                    BoundKeyState.Down,
                    NetCoordinates.Invalid,
                    ScreenCoordinates.Invalid,
                    NetEntity.Invalid),
                SourceTick = new GameTick(120),
                Sequence = 100,
            };
            var up = new MsgEntity()
            {
                MsgChannel = channel,
                Type = EntityMessageType.SystemMessage,
                SystemMessage = new FullInputCmdMessage(
                    new GameTick(115),
                    0,
                    function,
                    BoundKeyState.Up,
                    NetCoordinates.Invalid,
                    ScreenCoordinates.Invalid,
                    NetEntity.Invalid),
                SourceTick = new GameTick(115),
                Sequence = 101,
            };

            Assert.That(state.Queue(down), Is.True);
            Assert.That(state.Queue(up), Is.True);
            Assert.That(up.SourceTick, Is.EqualTo(down.SourceTick));

            var pq = new PriorityQueue<(ulong, MsgEntity)>(new ServerEntityManager.MessageSequenceComparer())
            {
                (1, down),
                (2, up),
            };

            Assert.That(pq.Take().Item2, Is.EqualTo(down));
            Assert.That(pq.Take().Item2, Is.EqualTo(up));
        }

        [Test]
        public void TestSequencedMessagesRejectStaleSequences()
        {
            var state = new ServerEntityManager.SequencedMessageState();

            var first = new MsgEntity() {SourceTick = new GameTick(120), Sequence = 100};
            var duplicate = new MsgEntity() {SourceTick = new GameTick(121), Sequence = 100};
            var alreadyProcessed = new MsgEntity() {SourceTick = new GameTick(122), Sequence = 99};

            Assert.That(state.Queue(first), Is.True);
            Assert.That(state.Queue(duplicate), Is.False);

            var processedState = new ServerEntityManager.SequencedMessageState();
            Assert.That(processedState.MarkProcessed(99), Is.True);
            Assert.That(processedState.MarkProcessed(100), Is.True);
            Assert.That(processedState.Queue(alreadyProcessed), Is.False);
        }

        /// <summary>
        /// Input commands and other sequenced messages arrive on different channels, so the acknowledged sequence
        /// only moves past sequences that have all been processed.
        /// </summary>
        [Test]
        public void TestProcessedSequenceWaitsForGaps()
        {
            var state = new ServerEntityManager.SequencedMessageState();

            Assert.That(state.MarkProcessed(1), Is.True);
            Assert.That(state.MarkProcessed(3), Is.True);
            Assert.That(state.LastProcessedSequence, Is.EqualTo(1));

            // Late arrival of an earlier sequence is still allowed in.
            Assert.That(state.Queue(new MsgEntity {SourceTick = new GameTick(10), Sequence = 2}), Is.True);
            Assert.That(state.MarkProcessed(3), Is.False);

            Assert.That(state.MarkProcessed(2), Is.True);
            Assert.That(state.LastProcessedSequence, Is.EqualTo(3));
            Assert.That(state.MarkProcessed(2), Is.False);
        }

        /// <summary>
        /// A sequence that never arrives can't hold back the acknowledged sequence forever.
        /// </summary>
        [Test]
        public void TestProcessedSequenceGivesUpOnMissingSequence()
        {
            var state = new ServerEntityManager.SequencedMessageState();

            for (var i = 2u; i <= 258; i++)
            {
                Assert.That(state.MarkProcessed(i), Is.True);
            }

            Assert.That(state.LastProcessedSequence, Is.EqualTo(258));
            Assert.That(state.MarkProcessed(1), Is.False);
        }

        [Test]
        public void TestInputCommandsQueueInOrder()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var tick = new GameTick(10);

            Assert.That(state.QueueInput(0, 1, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(state.QueueInput(1, 2, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));

            // The same commands again in the next message are skipped and the new one after them is taken.
            var next = new GameTick(11);
            Assert.That(state.QueueInput(0, 1, ref next), Is.EqualTo(ServerEntityManager.InputQueueResult.Duplicate));
            Assert.That(state.QueueInput(1, 2, ref next), Is.EqualTo(ServerEntityManager.InputQueueResult.Duplicate));
            Assert.That(state.QueueInput(2, 3, ref next), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(state.LastQueuedInputSequence, Is.EqualTo(3));
        }

        [Test]
        public void TestInputCommandsStopAtGap()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var tick = new GameTick(10);

            Assert.That(state.QueueInput(0, 1, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));

            // The message carrying 2 was lost and this one starts after it.
            Assert.That(state.QueueInput(2, 3, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Stop));
            Assert.That(state.LastQueuedInputSequence, Is.EqualTo(1));

            // If they're out of order then drop em.
            Assert.That(state.QueueInput(1, 1, ref tick), Is.EqualTo(ServerEntityManager.InputQueueResult.Stop));
        }

        [Test]
        public void TestInputCommandsDoNotMoveBackwardsInTime()
        {
            var state = new ServerEntityManager.SequencedMessageState();
            var down = new GameTick(120);
            var up = new GameTick(115);

            Assert.That(state.QueueInput(0, 1, ref down), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(state.QueueInput(1, 2, ref up), Is.EqualTo(ServerEntityManager.InputQueueResult.Queue));
            Assert.That(up, Is.EqualTo(new GameTick(120)));
        }
    }
}
