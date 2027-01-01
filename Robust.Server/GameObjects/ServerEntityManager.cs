using System;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using JetBrains.Annotations;
using Prometheus;
using Robust.Server.GameStates;
using Robust.Server.Player;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
#if EXCEPTION_TOLERANCE
using Robust.Shared.Exceptions;
#endif
using Robust.Shared.GameObjects;
using Robust.Shared.Input;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Replays;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameObjects
{
    /// <summary>
    /// Manager for entities -- controls things like template loading and instantiation
    /// </summary>
    [UsedImplicitly] // DI Container
    public sealed partial class ServerEntityManager : EntityManager, IServerEntityManager
    {
        private static readonly Gauge EntitiesCount = Metrics.CreateGauge(
            "robust_entities_count",
            "Amount of alive entities.");

        [Dependency] private IReplayRecordingManager _replay = default!;
        [Dependency] private IServerNetManager _networkManager = default!;
        [Dependency] private IGameTiming _gameTiming = default!;
        [Dependency] private IPlayerManager _playerManager = default!;
        [Dependency] private IConfigurationManager _configurationManager = default!;
        [Dependency] private ServerTickTiming _tickTiming = default!;
#if EXCEPTION_TOLERANCE
        [Dependency] private IRuntimeLog _runtimeLog = default!;
#endif

        private ISawmill _netEntSawmill = default!;
        private PvsSystem _pvs = default!;
        private Histogram? _tickUpdateHistogram;
        private Histogram.Child? _entityNetHistogram;

        public override void Initialize()
        {
            _netEntSawmill = LogManager.GetSawmill("net.ent");

            SetupNetworking();
            ReceivedSystemMessage += RaiseNetworkBroadcast;

            base.Initialize();
        }

        public override void Startup()
        {
            base.Startup();
            _pvs = System<PvsSystem>();
        }

        internal override EntityUid CreateEntity(string? prototypeName, out MetaDataComponent metadata, IEntityLoadContext? context = null)
        {
            if (prototypeName == null)
                return base.CreateEntity(prototypeName, out metadata, context);

            if (!PrototypeManager.TryIndex<EntityPrototype>(prototypeName, out var prototype))
                throw new EntityCreationException($"Attempted to spawn an entity with an invalid prototype: {prototypeName}");

            var entity = base.CreateEntity(prototype, out metadata, context);

            // At this point in time, all data configure on the entity *should* be purely from the prototype.
            // As such, we can reset the modified ticks to Zero,
            // which indicates "not different from client's own deserialization".
            // So the initial data for the component or even the creation doesn't have to be sent over the wire.
            ClearTicks(entity, prototype);
            return entity;
        }

        /// <inheritdoc />
        public override void RaiseSharedEvent<T>(T message, EntityUid? user = null)
        {
            if (user != null)
            {
                var filter = Filter.Broadcast().RemoveWhereAttachedEntity(e => e == user.Value);
                foreach (var session in filter.Recipients)
                {
                    EntityNetManager.SendSystemNetworkMessage(message, session.Channel);
                }
            }
            else
            {
                EntityNetManager.SendSystemNetworkMessage(message);
            }
        }

        /// <inheritdoc />
        public override void RaiseSharedEvent<T>(T message, ICommonSession? user = null)
        {
            if (user != null)
            {
                var filter = Filter.Broadcast().RemovePlayer(user);
                foreach (var session in filter.Recipients)
                {
                    EntityNetManager.SendSystemNetworkMessage(message, session.Channel);
                }
            }
            else
            {
                EntityNetManager.SendSystemNetworkMessage(message);
            }
        }

        private void ClearTicks(EntityUid entity, EntityPrototype prototype)
        {
            foreach (var (netId, component) in GetNetComponents(entity))
            {
                // Make sure to ONLY get components that are defined in the prototype.
                // Others could be instantiated directly by AddComponent (e.g. ContainerManager).
                // And those aren't guaranteed to exist on the client, so don't clear them.
                var compName = ComponentFactory.GetComponentName(netId);
                if (prototype.Components.ContainsKey(compName))
                    component.ClearTicks();
            }
        }

        internal override void SetLifeStage(MetaDataComponent meta, EntityLifeStage stage)
        {
            base.SetLifeStage(meta, stage);
            _pvs.SyncMetadata(meta);
        }

        #region IEntityNetworkManager impl

        public override IEntityNetworkManager EntityNetManager => this;

        /// <inheritdoc />
        public event EventHandler<object>? ReceivedSystemMessage;

        private readonly PriorityQueue<(ulong arrival, MsgEntity msg)> _queue = new(new MessageSequenceComparer());

        // PriorityQueue isn't stable, and non-predicted messages all have Sequence 0.
        // Without this, same-tick messages from a client could be dispatched in a different order than they were sent.
        private ulong _incomingMsgSequence;

        // Sequenced client messages need scheduling state per session; SourceTick alone can reorder them.
        private readonly Dictionary<ICommonSession, SequencedMessageState> _sequencedMessageStates =
            new();

        private static readonly TimeSpan LateMessageLogInterval = TimeSpan.FromSeconds(1);
        private bool _logLateMsgs;
        private TimeSpan _nextLateMessageLog;
        private int _lateMessageCount;
        private uint _maxLateMessageTicks;
        internal EntityNetDiagnostics? EntityNetTiming { get; private set; }
        private int _entityNetTimingLevel;
        private Action<Delegate, long>? _entityNetHandlerObserver;
        private readonly HashSet<INetChannel> _disconnectedChannels = new(ReferenceEqualityComparer.Instance);
        private int _maxTickLead;
        private int _maxQueuedPerClient;

        /// <inheritdoc />
        public void SetupNetworking()
        {
            _networkManager.RegisterNetMessage<MsgEntity>(HandleEntityNetworkMessage);
            _networkManager.RegisterNetMessage<MsgInputCmds>(HandleInputCmds);

            _playerManager.PlayerStatusChanged += OnPlayerStatusChanged;

            _configurationManager.OnValueChanged(CVars.NetLogLateMsg, enabled =>
            {
                _logLateMsgs = enabled;
                _lateMessageCount = 0;
                _maxLateMessageTicks = 0;
            }, true);
            _configurationManager.OnValueChanged(EntityNetDiagnostics.LevelCVar,
                level => _entityNetTimingLevel = Math.Clamp(level, 0, 2), true);
            _configurationManager.OnValueChanged(CVars.NetEntityMsgMaxTickLead, i => _maxTickLead = i, true);
            _configurationManager.OnValueChanged(CVars.NetEntityMsgMaxQueuedPerClient, i => _maxQueuedPerClient = i, true);
        }

        /// <inheritdoc />
        public override void TickUpdate(float frameTime, bool noPredictions, Histogram? histogram)
        {
            UpdateTickHistogram(histogram);

            if ((EntityNetTiming?.Level ?? 0) != _entityNetTimingLevel)
                EntityNetTiming = _entityNetTimingLevel == 0 ? null : new EntityNetDiagnostics(_entityNetTimingLevel);

            var diagnostics = EntityNetTiming;
            var timing = ((EntitySystemManager) EntitySysManager).UpdateTiming;
            var started = timing != null ? Stopwatch.GetTimestamp() : 0;
            using (_entityNetHistogram?.NewTimer())
            {
                if (_disconnectedChannels.Count != 0)
                    PurgeQueuedMessages();

                if (diagnostics == null && !_tickTiming.Collecting)
                {
                    while (_queue.Count != 0 && _queue.Peek().msg.SourceTick <= _gameTiming.CurTick)
                        DispatchEntityNetworkMessage(_queue.Take().msg);
                }
                else
                    DrainMeasuredEntityMessages(diagnostics);
            }
            timing?.Invoke("engine.EntityNet", Stopwatch.GetTimestamp() - started);
            if (diagnostics != null)
                diagnostics.Flush(_netEntSawmill, Stopwatch.GetTimestamp());

            if (_lateMessageCount > 0 && _gameTiming.RealTime >= _nextLateMessageLog)
            {
                _netEntSawmill.Warning("Received {Count} entity messages with an older source tick (maximum source tick difference: {Ticks} ticks).",
                    _lateMessageCount, _maxLateMessageTicks);
                _lateMessageCount = 0;
                _maxLateMessageTicks = 0;
                _nextLateMessageLog = _gameTiming.RealTime + LateMessageLogInterval;
            }

            base.TickUpdate(frameTime, noPredictions, histogram);

            EntitiesCount.Set(Entities.Count);
        }

        private void UpdateTickHistogram(Histogram? histogram)
        {
            if (ReferenceEquals(_tickUpdateHistogram, histogram))
                return;

            _tickUpdateHistogram = histogram;
            _entityNetHistogram = histogram?.WithLabels("EntityNet");
        }

        public uint GetLastMessageSequence(ICommonSession? session)
        {
            return session != null && _sequencedMessageStates.TryGetValue(session, out var state)
                   && ReferenceEquals(state.Channel, session.Channel)
                ? state.LastProcessedSequence
                : 0;
        }

        /// <inheritdoc />
        public void SendSystemNetworkMessage(EntityEventArgs message, bool recordReplay = true)
        {
            var newMsg = new MsgEntity();
            newMsg.Type = EntityMessageType.SystemMessage;
            newMsg.SystemMessage = message;
            newMsg.SourceTick = _gameTiming.CurTick;

            if (recordReplay)
                _replay.RecordServerMessage(message);

            _networkManager.ServerSendToAll(newMsg);
        }

        /// <inheritdoc />
        public void SendSystemNetworkMessage(EntityEventArgs message, INetChannel targetConnection)
        {
            var newMsg = new MsgEntity();
            newMsg.Type = EntityMessageType.SystemMessage;
            newMsg.SystemMessage = message;
            newMsg.SourceTick = _gameTiming.CurTick;

            _networkManager.ServerSendMessage(newMsg, targetConnection);
        }

        private void HandleEntityNetworkMessage(MsgEntity message)
        {
            // The transport is connected before the player session is ready to send entity messages.
            if (!TryGetEntityMessageSession(message.MsgChannel, out var player))
                return;

            if (_logLateMsgs)
            {
                var currentTick = _gameTiming.CurTick;
                if (message.SourceTick < currentTick)
                {
                    _lateMessageCount++;
                    _maxLateMessageTicks = Math.Max(_maxLateMessageTicks, currentTick.Value - message.SourceTick.Value);
                }
            }

            // Limit the tick before sequencing raises the lower bound for later messages.
            message.SourceTick = ClampSourceTick(message.SourceTick);
            ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(_sequencedMessageStates, player);
            if (!state.Queue(message))
                return;

            // Tag each message with an increasing arrival number, so ties keep the order they came in
            EnqueueEntityMessage(message, ref state);
        }

        private bool EnqueueEntityMessage(MsgEntity message, ref SequencedMessageState state)
        {
            if (!message.MsgChannel.IsConnected)
                return false;
            if (!state.TrySchedule(message.SourceTick, _gameTiming.CurTick, _gameTiming.TickRate, _maxQueuedPerClient))
            {
                message.MsgChannel.Disconnect("Too many pending or out-of-range game commands. Please reconnect.");
                return false;
            }
            _queue.Add((++_incomingMsgSequence, message));
            EntityNetTiming?.Enqueued(_incomingMsgSequence, message.SourceTick, _gameTiming.CurTick,
                Stopwatch.GetTimestamp());
            return true;
        }

        private void HandleInputCmds(MsgInputCmds message)
        {
            if (!TryGetEntityMessageSession(message.MsgChannel, out var player))
                return;
            ref var state = ref CollectionsMarshal.GetValueRefOrAddDefault(
                _sequencedMessageStates,
                player,
                out _);

            // Commands repeat until acknowledged, so most are duplicates due to ping.
            var previous = message.PreviousSequence;
            foreach (var cmd in message.Commands)
            {
                uint sequence;
                GameTick tick;
                EntityEventArgs systemMessage;

                switch (cmd)
                {
                    case FullInputCmdMessage input:
                        sequence = input.InputSequence;
                        tick = input.Tick;
                        systemMessage = input;
                        break;
                    // Only events that opted in may skip the reliable channel.
                    case SequencedPredictiveEvent { Event: { } ev } sequenced
                        when ev.GetType().IsDefined(typeof(RedundantPredictiveEventAttribute), false):
                        sequence = sequenced.Sequence;
                        tick = sequenced.Tick;
                        systemMessage = ev;
                        break;
                    default:
                        return;
                }

                // Same as in HandleEntityNetworkMessage, this has to happen before sequencing.
                tick = ClampSourceTick(tick);

                var result = state.QueueInput(previous, sequence, ref tick);

                if (result == InputQueueResult.Stop)
                    return;

                previous = sequence;

                if (result == InputQueueResult.Duplicate)
                    continue;

                var entityMsg = new MsgEntity
                {
                    Type = EntityMessageType.SystemMessage,
                    SystemMessage = systemMessage,
                    SourceTick = tick,
                    Sequence = sequence,
                    MsgChannel = message.MsgChannel,
                    FromInputPacket = true,
                };

                if (_logLateMsgs && tick < _gameTiming.CurTick)
                {
                    _lateMessageCount++;
                    _maxLateMessageTicks = Math.Max(_maxLateMessageTicks, _gameTiming.CurTick.Value - tick.Value);
                }

                if (!EnqueueEntityMessage(entityMsg, ref state))
                    return;
            }
        }

        private GameTick ClampSourceTick(GameTick tick)
        {
            var current = _gameTiming.CurTick;
            var lead = (uint) Math.Max(_maxTickLead, 0);
            return tick > current && tick.Value - current.Value > lead
                ? new GameTick(current.Value + lead)
                : tick;
        }

        private void PurgeQueuedMessages()
        {
            // За один тик могут выйти сразу несколько игроков. Убираем их команды за один проход.
            _queue.RemoveWhere(entry =>
            {
                if (!_disconnectedChannels.Contains(entry.msg.MsgChannel))
                    return false;

                EntityNetTiming?.Discard(entry.arrival);
                return true;
            });
            _disconnectedChannels.Clear();
        }

        private void DrainMeasuredEntityMessages(EntityNetDiagnostics? diagnostics)
        {
            var sample = new ServerTickTiming.EntityNetTiming { Queued = _queue.Count };
            diagnostics?.BeginDrain(_queue.Count, Stopwatch.GetTimestamp(), GC.GetTotalPauseDuration().Ticks);
            while (_queue.Count != 0 && _queue.Peek().msg.SourceTick <= _gameTiming.CurTick)
            {
                var takeStart = diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                var (arrival, message) = _queue.Take();
                var taken = Stopwatch.GetTimestamp();
                diagnostics?.Dequeued(arrival, takeStart, taken);
                var outcome = DispatchEntityNetworkMessage(message, diagnostics);
                var elapsed = Stopwatch.GetTimestamp() - taken;
                diagnostics?.RecordDispatch(message.SystemMessage?.GetType(), elapsed, outcome);
                sample.Handled++;
                if (elapsed <= sample.Slowest)
                    continue;

                sample.Slowest = elapsed;
                sample.SlowestType = message.SystemMessage?.GetType();
                sample.SourceTick = message.SourceTick;
                sample.FromInputPacket = message.FromInputPacket;
            }

            sample.Remaining = _queue.Count;
            if (_tickTiming.Collecting)
                _tickTiming.RecordEntityNet(in sample);

            diagnostics?.EndDrain(_gameTiming.CurTick, _queue.Count, Stopwatch.GetTimestamp(),
                GC.GetTotalPauseDuration().Ticks);
        }

        private EntityNetDiagnostics.Outcome DispatchEntityNetworkMessage(
            MsgEntity message, EntityNetDiagnostics? diagnostics = null)
        {
            // A queued message can outlive the session or channel that sent it.
            if (!TryGetEntityMessageSession(message.MsgChannel, out var player))
                return EntityNetDiagnostics.Outcome.Dropped;


            ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(_sequencedMessageStates, player);
            state.PendingCommands--;
            if (message.Sequence != 0)
            {
                // Stale queued messages must not overwrite newer input state.
                if (!state.MarkProcessed(message.Sequence))
                    return EntityNetDiagnostics.Outcome.Dropped;
            }

#if EXCEPTION_TOLERANCE
            try
#endif
            {
                switch (message.Type)
                {
                    case EntityMessageType.SystemMessage:
                        var prepare = diagnostics != null ? Stopwatch.GetTimestamp() : 0;
                        var msg = message.SystemMessage;
                        var messageType = msg.GetType();
                        var sessionType = typeof(EntitySessionMessage<>).MakeGenericType(messageType);
                        var sessionMsg =
                            Activator.CreateInstance(sessionType, new EntitySessionEventArgs(player), msg)!;
                        if (diagnostics == null)
                        {
                            ReceivedSystemMessage?.Invoke(this, msg);
                            ReceivedSystemMessage?.Invoke(this, sessionMsg);
                        }
                        else
                        {
                            diagnostics.RecordPreparation(Stopwatch.GetTimestamp() - prepare);
                            RaiseMeasuredSystemMessage(msg, messageType, diagnostics, EntityNetDiagnostics.Stage.Ordinary);
                            RaiseMeasuredSystemMessage(sessionMsg, messageType, diagnostics, EntityNetDiagnostics.Stage.Session);
                        }

                        return EntityNetDiagnostics.Outcome.Processed;
                }
            }
#if EXCEPTION_TOLERANCE
            catch (Exception e)
            {
                _runtimeLog.LogException(e, $"{nameof(DispatchEntityNetworkMessage)}({message.Type})");
                return EntityNetDiagnostics.Outcome.Failed;
            }
#endif
            return EntityNetDiagnostics.Outcome.Dropped;
        }

        private void RaiseNetworkBroadcast(object? sender, object message)
        {
            if (_entityNetHandlerObserver is { } observer)
                EventBusInternal.RaiseMeasuredNetworkEvent(message, observer);
            else
                EventBus.RaiseEvent(EventSource.Network, message);
        }

        private void RaiseMeasuredSystemMessage(object message, Type type, EntityNetDiagnostics diagnostics,
            EntityNetDiagnostics.Stage stage)
        {
            _entityNetHandlerObserver = diagnostics.ObserveHandlers(type, stage);
            var started = Stopwatch.GetTimestamp();
            try
            {
                ReceivedSystemMessage?.Invoke(this, message);
            }
            finally
            {
                _entityNetHandlerObserver = null;
                diagnostics.RecordStage(stage, Stopwatch.GetTimestamp() - started);
            }
        }

        private bool TryGetEntityMessageSession(
            INetChannel channel,
            [NotNullWhen(true)] out ICommonSession? player)
        {
            player = null;
            if (!channel.IsConnected || !_playerManager.TryGetSessionByChannel(channel, out player) ||
                !ReferenceEquals(player.Channel, channel))
                return false;

            ref var state = ref CollectionsMarshal.GetValueRefOrNullRef(_sequencedMessageStates, player);
            if (global::System.Runtime.CompilerServices.Unsafe.IsNullRef(ref state))
                return false;

            // A replacement connection starts its command stream at one. Reject
            // queued packets from the previous channel before touching this state.
            if (!ReferenceEquals(state.Channel, channel))
                state = new SequencedMessageState { Channel = channel };
            return true;
        }

        private void OnPlayerStatusChanged(object? sender, SessionStatusEventArgs args)
        {
            switch (args.NewStatus)
            {
                case SessionStatus.Connected:
                    _sequencedMessageStates.Add(args.Session, default);
                    break;

                case SessionStatus.Disconnected:
                    if (_sequencedMessageStates.Remove(args.Session, out var state)
                        && state.PendingCommands > 0 && state.Channel != null)
                        _disconnectedChannels.Add(state.Channel);
                    break;
            }
        }

        /// <summary>
        /// Per-session state for preserving client sequence order through SourceTick scheduling.
        /// </summary>
        internal struct SequencedMessageState
        {
            // The wire queue budget ends at deserialization. Do not retain arbitrary
            // future ticks or let one session fill the scheduling heap indefinitely.
            internal INetChannel? Channel;
            internal int PendingCommands;
            internal bool TrySchedule(GameTick tick, GameTick current, int tickRate, int maxQueued = 4096)
            {
                if (PendingCommands >= Math.Min(maxQueued, 4096) ||
                    (tick > current && tick.Value - current.Value > Math.Max(512, 30 * tickRate)))
                    return false;

                PendingCommands++;
                return true;
            }

            /// <summary>
            /// Every sequenced message up to and including this one has been dispatched to systems.
            /// Input commands and other messages arrive on separate channels, so later sequences can be
            /// dispatched first, those wait in <see cref="ProcessedAhead"/>.
            /// </summary>
            public uint LastProcessedSequence;

            /// <summary>
            /// Dispatched sequences above <see cref="LastProcessedSequence"/>.
            /// </summary>
            public HashSet<uint>? ProcessedAhead;

            /// <summary>
            /// Highest sequenced message admitted to the scheduling queue from the reliable stream.
            /// </summary>
            public uint LastQueuedSequence;

            /// <summary>
            /// Last effective SourceTick assigned to a queued sequenced message from the reliable stream.
            /// </summary>
            public GameTick LastScheduledTick;

            /// <summary>
            /// Highest input command admitted to the scheduling queue from <see cref="MsgInputCmds"/>.
            /// </summary>
            public uint LastQueuedInputSequence;

            /// <summary>
            /// Last effective SourceTick assigned to a queued input command.
            /// </summary>
            public GameTick LastScheduledInputTick;

            /// <summary>
            /// Decides what to do with the next command of a <see cref="MsgInputCmds"/>.
            /// </summary>
            public InputQueueResult QueueInput(uint previous, uint sequence, ref GameTick tick)
            {
                // Commands are sent oldest first so this is cooked somehow.
                if (sequence <= previous)
                    return InputQueueResult.Stop;

                if (sequence <= LastQueuedInputSequence)
                    return InputQueueResult.Duplicate;

                // We're missing the commands in between, just wait for the later message that probably has them from a repeat.
                if (previous != LastQueuedInputSequence)
                    return InputQueueResult.Stop;

                if (tick < LastScheduledInputTick)
                    tick = LastScheduledInputTick;
                else
                    LastScheduledInputTick = tick;

                LastQueuedInputSequence = sequence;
                return InputQueueResult.Queue;
            }

            /// <summary>
            /// Validates a newly arrived sequenced message before queueing.
            /// </summary>
            public bool Queue(MsgEntity message)
            {
                if (message.Sequence == 0)
                    return true;

                if (message.Sequence <= LastProcessedSequence
                    || message.Sequence <= LastQueuedSequence
                    || ProcessedAhead?.Contains(message.Sequence) == true)
                {
                    return false;
                }

                if (message.SourceTick < LastScheduledTick)
                {
                    // Do not let a later sequence execute before an earlier message.
                    message.SourceTick = LastScheduledTick;
                }
                else
                {
                    LastScheduledTick = message.SourceTick;
                }

                LastQueuedSequence = message.Sequence;
                return true;
            }

            /// <summary>
            /// Marks a queued sequenced message as dispatched, rejecting stale duplicates.
            /// </summary>
            public bool MarkProcessed(uint sequence)
            {
                if (sequence <= LastProcessedSequence)
                    return false;

                if (sequence != LastProcessedSequence + 1)
                {
                    ProcessedAhead ??= new HashSet<uint>();
                    if (!ProcessedAhead.Add(sequence))
                        return false;

                    // Something before these never arrived; stop waiting for it rather than leave every later
                    // sequence unacknowledged.
                    if (ProcessedAhead.Count > 256)
                    {
                        foreach (var ahead in ProcessedAhead)
                        {
                            LastProcessedSequence = Math.Max(LastProcessedSequence, ahead);
                        }

                        ProcessedAhead.Clear();
                    }

                    return true;
                }

                LastProcessedSequence = sequence;
                while (ProcessedAhead != null && ProcessedAhead.Remove(LastProcessedSequence + 1))
                {
                    LastProcessedSequence++;
                }

                return true;
            }
        }

        internal enum InputQueueResult : byte
        {
            /// <summary>
            /// New command, queue it.
            /// </summary>
            Queue,

            /// <summary>
            /// Already queued from an earlier message, skip it.
            /// </summary>
            Duplicate,

            /// <summary>
            /// Can't take this command or any after it in the message.
            /// </summary>
            Stop,
        }

        internal sealed class MessageSequenceComparer : IComparer<(ulong arrival, MsgEntity msg)>
        {
            public int Compare((ulong arrival, MsgEntity msg) x, (ulong arrival, MsgEntity msg) y)
            {
                // Earliest first: by tick, then by sequence, then by arrival.
                var cmp = y.msg.SourceTick.CompareTo(x.msg.SourceTick);
                if (cmp == 0)
                    cmp = y.msg.Sequence.CompareTo(x.msg.Sequence);
                if (cmp == 0)
                    cmp = y.arrival.CompareTo(x.arrival);

                return cmp;
            }
        }

        #endregion
    }
}
