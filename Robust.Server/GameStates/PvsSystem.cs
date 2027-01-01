using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Extensions.ObjectPool;
using Prometheus;
using Robust.Server.Configuration;
using Robust.Server.GameObjects;
using Robust.Server.Player;
using Robust.Server.Replays;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Dependency = Robust.Shared.IoC.DependencyAttribute;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem : EntitySystem
{
    [Dependency] private Diagnostics.ServerMemoryDiagnostics _memoryDiagnostics = default!;
    [Dependency] private IConfigurationManager _configManager = default!;
    [Dependency] private IServerEntityNetworkManager _netEntMan = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IParallelManager _parallelManager = default!;
    [Dependency] private IServerGameStateManager _serverGameStateManager = default!;
    [Dependency] private ServerTickTiming _tickTiming = default!;
    [Dependency] private IServerNetConfigurationManager _netConfigManager = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private InputSystem _input = default!;
    [Dependency] private IServerNetManager _netMan = default!;
    [Dependency] private IParallelManagerInternal _parallelMgr = default!;
    [Dependency] private PvsOverrideSystem _pvsOverride = default!;
    [Dependency] private IServerReplayRecordingManager _replay = default!;
    [Dependency] private SharedMapSystem _maps = default!;
    private readonly SharedMapSystem.TileSnapshotCache _tileSnapshots = new();

    // TODO make this a cvar. Make it in terms of seconds and tie it to tick rate?
    // Main issue is that I CBF figuring out the logic for handling it changing mid-game.
    public const int DirtyBufferSize = 20;

    private static readonly TimeSpan FullStateRequestCooldown = TimeSpan.FromSeconds(1);
    // Note: If a client has ping higher than TickBuffer / TickRate, then the server will treat every entity as if it
    // had entered PVS for the first time. Note that due to the PVS budget, this buffer is easily overwhelmed.

    /// <summary>
    /// See <see cref="CVars.NetForceAckThreshold"/>.
    /// </summary>
    public int ForceAckThreshold { get; private set; }

    /// <summary>
    /// Is view culling enabled, or will we send the whole map?
    /// </summary>
    public bool CullingEnabled { get; private set; }

    /// <summary>
    /// <see cref="CVars.NetPvsUnackedEnterBudget"/>.
    /// </summary>
    private int _unackedEnterBudget;

    /// <summary>
    /// Size of the side of the view bounds square. Related to <see cref="CVars.NetMaxUpdateRange"/>
    /// </summary>
    private float _viewSize;

    /// <summary>
    /// Size of the side of the priority view bounds square. Related to <see cref="CVars.NetPvsPriorityRange"/>
    /// </summary>
    private float _priorityViewSize;

    /// <summary>
    /// Per-tick ack data to avoid re-allocating.
    /// </summary>
    internal readonly HashSet<ICommonSession> PendingAcks = new();

    private PvsChunkJob _chunkJob;
    private PvsLeaveJob _leaveJob;
    private readonly PvsDeletionsJob _deletionJob = new();
    private PvsSendJob _sendJob;
    private GameTick _sendTick;

    private EntityQuery<EyeComponent> _eyeQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private uint _oldestAck;
    private GameTick _lastOldestAck = GameTick.Zero;

    /// <summary>
    /// Shared retention is governed by the oldest client baseline, while packets use their own baseline.
    /// </summary>
    private readonly PvsDeletionHistory _deletionHistory = new();

    private readonly HashSet<EntityUid> _toDelete = new();

    /// <summary>
    /// The sessions that are currently being processed. Note that this is in general used by parallel & async tasks.
    /// Hence player disconnection processing is deferred and only run via <see cref="ProcessDisconnections"/>.
    /// </summary>
    private PvsSession[] _sessions = Array.Empty<PvsSession>();

    private bool _async;

    private DefaultObjectPool<PvsThreadResources> _threadResourcesPool = default!;
    private EntityEventBus.DirectedEventHandler?[]? _getStateHandlers;

    private static readonly Histogram Histogram = Metrics.CreateHistogram("robust_game_state_update_usage",
        "Amount of time spent processing different parts of the game state update", new HistogramConfiguration
        {
            LabelNames = new[] {"area"},
            Buckets = Histogram.ExponentialBuckets(0.000_001, 1.5, 25)
        });

    public override void Initialize()
    {
        _memoryDiagnostics.CollectCounters += CollectMemoryCounters;
        base.Initialize();

        if (Marshal.SizeOf<PvsMetadata>() != Marshal.SizeOf<PvsData>())
            throw new Exception($"Pvs struct sizes must match");

        _sendJob = new PvsSendJob(this);
        _leaveJob = new PvsLeaveJob(this);
        _chunkJob = new PvsChunkJob(this);

        _eyeQuery = GetEntityQuery<EyeComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<MapRemovedEvent>(OnMapChanged);
        SubscribeLocalEvent<GridRemovalEvent>(OnGridRemoved);
        SubscribeLocalEvent<TransformComponent, TransformStartupEvent>(OnTransformStartup);
        SubscribeLocalEvent<ChunkEntityAddedEvent>(OnChunkEntityAdded);
        SubscribeLocalEvent<ChunkEntityRemovedEvent>(OnChunkEntityRemoved);
        _playerManager.PlayerStatusChanged += OnPlayerStatusChanged;
        _transform.OnBeforeMoveEvent += OnEntityMove;
        EntityManager.EntityAdded += OnEntityAdded;
        EntityManager.EntityDeleted += OnEntityDeleted;
        EntityManager.AfterEntityFlush += AfterEntityFlush;
        EntityManager.BeforeEntityTerminating += OnEntityTerminating;

        Subs.CVar(_configManager, CVars.NetPVS, SetPvs, true);
        Subs.CVar(_configManager, CVars.NetMaxUpdateRange, OnViewsizeChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsPriorityRange, OnPriorityRangeChanged, true);
        Subs.CVar(_configManager, CVars.NetForceAckThreshold, OnForceAckChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsUnackedEnterBudget, v => _unackedEnterBudget = v, true);
        Subs.CVar(_configManager, CVars.NetPvsAsync, OnAsyncChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsCompressLevel, ResetParallelism, true);

        _serverGameStateManager.ClientAck += OnClientAck;
        _serverGameStateManager.ClientRequestFull += OnClientRequestFull;
        _parallelMgr.ParallelCountChanged += ResetParallelism;

        InitializeDirty();
        InitializePvsArray();
        InitializeUpdateBudget();
    }

    public override void Shutdown()
    {
        _memoryDiagnostics.CollectCounters -= CollectMemoryCounters;
        StopPvsLanes();
        base.Shutdown();

        _playerManager.PlayerStatusChanged -= OnPlayerStatusChanged;
        _transform.OnBeforeMoveEvent -= OnEntityMove;
        EntityManager.EntityAdded -= OnEntityAdded;
        EntityManager.EntityDeleted -= OnEntityDeleted;
        EntityManager.AfterEntityFlush -= AfterEntityFlush;
        EntityManager.BeforeEntityTerminating -= OnEntityTerminating;

        _parallelMgr.ParallelCountChanged -= ResetParallelism;

        _serverGameStateManager.ClientAck -= OnClientAck;
        _serverGameStateManager.ClientRequestFull -= OnClientRequestFull;

        ClearPvsData();
        ShutdownDirty();
        _getStateHandlers = null;
        ClearComponentCandidates();
    }

    public override void Update(float frameTime)
    {
        if (!_tickTiming.Collecting)
        {
            ProcessDeletions();
            return;
        }

        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        ProcessDeletions();
        _tickTiming.RecordPvsMaintenance(System.Diagnostics.Stopwatch.GetTimestamp() - start);
    }

    /// <summary>
    /// Send this tick's game state data to players.
    /// </summary>
    internal void SendGameStates(ICommonSession[] players, ServerTickTiming? timing = null)
    {
        _getStateHandlers ??= EntityManager.EventBusInternal.GetNetCompEventHandlers<ComponentGetState>();
        timing?.SetAsyncPvs(_async);

        // Wait for pending jobs and process disconnected players
        ProcessDisconnections(timing);

        // Ensure each session has a PvsSession entry before starting any parallel jobs.
        CacheSessionData(players);
        timing?.Mark(ServerTickTiming.Phase.PvsPrepare);

        // Get visible chunks, and update any dirty chunks.
        BeforeSerializeStates();
        timing?.Mark(ServerTickTiming.Phase.PvsVisibilityAndAcks);

        // Construct & serialize the game state for each player (and update the replay).
        _measurePvs = timing?.Collecting == true;
        _detailPvs = _measurePvs && timing!.DetailLevel > 0;
        _pvsDiagnosticGeneration = timing?.CaptureGeneration ?? 0;
        _componentSampleSession = _detailPvs && timing!.DetailLevel >= 2 && _sessions.Length > 0
            ? (int)(_gameTiming.CurTick.Value % (uint)_sessions.Length) : -2;
        try
        {
            if (_sessions.Length >= 2)
                _maps.PvsTileSnapshots = _tileSnapshots;
            SerializeStates();
        }
        finally
        {
            _maps.PvsTileSnapshots = null;
            _tileSnapshots.Clear();
            ClearComponentCandidates();
        }
        timing?.Mark(ServerTickTiming.Phase.PvsSerialize);

        foreach (var uid in _toDelete)
        {
            QueueDel(uid);
        }
        _toDelete.Clear();
        timing?.Mark(ServerTickTiming.Phase.PvsCleanup);

        // Compress & send the states.
        SendStates();
        timing?.Mark(ServerTickTiming.Phase.PvsSend);

        // Cull deletion history.
        AfterSerializeStates();

        ProcessLeavePvs();
        timing?.Mark(ServerTickTiming.Phase.PvsCleanup);
    }

    private void ResetParallelism(int _) => ResetParallelism();
    private void ResetParallelism()
    {
        var compressLevel = _configManager.GetCVar(CVars.NetPvsCompressLevel);
        // The * 2 is because trusting .NET won't take more is what got this code into this mess in the first place.
        _threadResourcesPool = new DefaultObjectPool<PvsThreadResources>(new PvsThreadResourcesObjectPolicy(compressLevel), _parallelMgr.ParallelProcessCount * 2);
    }

    private void OnAsyncChanged(bool value)
    {
        _async = value;
    }

    private void OnClientRequestFull(ICommonSession session, GameTick tick, NetEntity? missingEntity)
    {
        if (!PlayerData.TryGetValue(session, out var pvsSession))
            return;

        // RequestFullState clears the client's buffer. It can still ACK incoming deltas
        // while waiting for a full, so a newer ACK does not supersede this request.
        var realTime = _gameTiming.RealTime;
        if (pvsSession.RequestedFull || pvsSession.FullStateRequestCooldownEnd > realTime)
        {
            pvsSession.DeferredFullRequest = _gameTiming.CurTick;
            return;
        }

        pvsSession.FullStateRequestCooldownEnd = realTime + FullStateRequestCooldown;

        var lastAcked = pvsSession.LastReceivedAck;

        var sb = new StringBuilder();
        sb.Append($"Client {session} requested full state on tick {tick}. Last Acked: {lastAcked}. Curtick: {_gameTiming.CurTick}.");

        if (missingEntity != null)
        {
            if (TryGetEntityData(missingEntity.Value, out var uid, out _))
            {
                sb.Append($" Apparently they received an entity without metadata: {ToPrettyString(uid)}.");
            }
            else
            {
                sb.Append($" Apparently they received an entity without metadata (No entity found).");
            }

            //sb.Append($" Entity last seen: {meta.PvsData[sessionData.Index].EntityLastAcked}");
        }

        Log.Warning(sb.ToString());
        ForceFullState(pvsSession);
    }

    private void ForceFullState(PvsSession session)
    {
        WaitSendTask();
        WaitLeaveTask();
        // The reset can be sent on this very tick. Advancing LastReceivedAck
        // here would accept its first grid page without a client ACK.
        session.PendingSnapshotTick = GameTick.Zero;
        session.PendingSnapshotTimestamp = 0;
        session.EarlySnapshotRetryTick = null;
        session.DeferredFullRequest = null;
        session.RequestedFull = true;
        _seenAllEnts.Remove(session.Session);
        session.FullResyncTick = _gameTiming.CurTick;
        ClearSendHistory(session);
        ClearPlayerPvsData(session);
    }

    private void OnViewsizeChanged(float value)
    {
        _viewSize = Math.Max(ChunkSize, value);
        OnPriorityRangeChanged(_configManager.GetCVar(CVars.NetPvsPriorityRange));
    }

    private void OnPriorityRangeChanged(float value)
    {
        _priorityViewSize = Math.Max(_viewSize, value);
    }

    private void OnForceAckChanged(int value)
    {
        ForceAckThreshold = value;
    }

    private void SetPvs(bool value)
    {
        _seenAllEnts.Clear();
        CullingEnabled = value;
    }

    private void CullDeletionHistory(GameTick oldestAck)
    {
        using var _ = Histogram.WithLabels("Cull History").NewTimer();
        CullDeletionHistoryUntil(oldestAck);
        _maps.CullDeletionHistory(oldestAck);
    }

    private void GetEntityStates(PvsSession session)
    {
        // First, we send the client's own viewers. we want to ALWAYS send these, regardless of any pvs budget.
        session.SuppressUpdateBudget = true;
        AddForcedEntities(session);
        session.SuppressUpdateBudget = false;

        // After processing the entity's viewers, we set actual, budget limits.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session.Channel != null)
        {
            session.Budget.NewLimit= _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityBudget);
            session.Budget.EnterLimit = _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityEnterBudget);
        }
        else
        {
            session.Budget.NewLimit= CVars.NetPVSEntityBudget.DefaultValue;
            session.Budget.EnterLimit = CVars.NetPVSEntityEnterBudget.DefaultValue;
        }

        session.Budget.EntryBytesLimit = EntryStateByteBudget;
        session.Budget.UnackedEnterLimit = _unackedEnterBudget;

        // Process all PVS overrides.
        AddAllOverrides(session);

        // Process all entities in visible PVS chunks
        AddPvsChunks(session);

#if DEBUG
        VerifySessionData(session);
#endif

        var toSend = session.ToSend!;
        session.ToSend = null;

        // Every accepted entity is unique and carries its previous LastSeen stamp.
        // Counting the intersection during construction also handles reordered chunks.
        if (session.LastSent is { } previous &&
            session.LastSerializedTick != GameTick.Zero && session.LastSerializedTick == _gameTiming.CurTick - 1 &&
            session.PreviousVisibleCount == previous.PreviouslySent.Count)
            session.LastSent = null;

        // Add the constructed list of visible entities to this client's history.
        if (!session.PreviouslySent.Add(_gameTiming.CurTick, toSend, out var oldEntry))
            return;

        var fromTick = session.FromTick;
        if (oldEntry.Value.Key <= fromTick || session.Overflow != null)
        {
            _entDataListPool.Return(oldEntry.Value.Value);
            return;
        }

        // The clients last ack is too late, the overflow dictionary size has been exceeded, and we will no
        // longer have information about the sent entities. This means we would no longer be able to add
        // entities to _ackedEnts.
        //
        // If the client has enough latency, this result in a situation where we must constantly assume that every entity
        // that needs to get sent to the client is being received by them for the first time.
        //
        // In order to avoid this, while also keeping the overflow dictionary limited in size, we keep a single
        // overflow state, so we can at least periodically update the acked entities.

        // This is pretty shit and there is probably a better way of doing this.
        session.Overflow = oldEntry.Value;
    }

#if DEBUG
    private void VerifySessionData(PvsSession pvsSession)
    {
        var toSend = pvsSession.ToSend!;
        var toSendSet = pvsSession.ToSendSet;
        toSendSet.Clear();

        foreach (var intPtr in toSend)
        {
            toSendSet.Add(IndexToNetEntity(intPtr));
        }
        DebugTools.AssertEqual(toSend.Count, toSendSet.Count);

        foreach (var intPtr in CollectionsMarshal.AsSpan(toSend))
        {
            ref var data = ref pvsSession.DataMemory.GetRef(intPtr.Index);
            DebugTools.AssertEqual(data.LastSeen, _gameTiming.CurTick);
        }

        pvsSession.PreviouslySent.TryGetValue(_gameTiming.CurTick - 1, out var lastSent);
        foreach (var intPtr in CollectionsMarshal.AsSpan(lastSent))
        {
            ref var data = ref pvsSession.DataMemory.GetRef(intPtr.Index);
            DebugTools.Assert(data.LastSeen != GameTick.Zero);
            DebugTools.AssertEqual(toSendSet.Contains(IndexToNetEntity(intPtr)), data.LastSeen == _gameTiming.CurTick);
            DebugTools.Assert(data.LastSeen == _gameTiming.CurTick
                              || data.LastSeen == _gameTiming.CurTick - 1);
        }
    }
#endif

    /// <summary>Capture viewer inputs once, before chunk selection and parallel state construction.</summary>
    internal void PrepareSessionViewData(PvsSession session)
    {
        GetSessionViewers(session);
        Array.Resize(ref session.ViewerData, session.Viewers.Length);
        session.ViewerMask = EyeComponent.DefaultVisibilityMask;
        for (var i = 0; i < session.Viewers.Length; i++)
        {
            var eye = session.Viewers[i];
            var scale = eye.Comp2?.PvsScale ?? 1;
            // Eye.Position is client-only; derive the position from the current server transform.
            var worldPos = _transform.GetWorldPosition(eye.Comp1) + (eye.Comp2?.Offset ?? Vector2.Zero);
            var range = Math.Max(_priorityViewSize * scale, 1) / 2f;
            session.ViewerData[i] = new PvsViewerData(new MapCoordinates(worldPos, eye.Comp1.MapID),
                MathF.Max(scale, .1f), range, eye.Comp1.MapUid);
            session.ViewerMask |= eye.Comp2?.VisibilityMask ?? EyeComponent.DefaultVisibilityMask;
        }
    }

    private void CullDeletionHistoryUntil(GameTick tick)
    {
        _deletionHistory.CullUntil(tick);
    }

    private void BeforeSerializeStates()
    {
        DebugTools.Assert(_chunks.Values.All(x => Exists(x.Map) && Exists(x.Root)));
        DebugTools.Assert(_chunkSets.Keys.All(Exists));

        ProcessQueuedAcks();

        // Switching to an unculled/debug view must not abandon states retained
        // by the visibility-only ACK path. Use the existing full-resync protocol,
        // on the game thread before any current-frame serialization starts.
        foreach (var session in _sessions)
        {
            if ((!CullingEnabled || session.DisableCulling) && session.PendingUpdates.Count != 0)
            {
                ForceFullState(session);
                continue;
            }

            if (session.DeferredFullRequest is not { } requested)
                continue;

            // Previous send jobs have joined. Only a full actually admitted after the
            // request can satisfy it. Never treat a paced delta as a full snapshot.
            if (session.RequestedFull)
            {
                if (session.PendingSnapshotTick >= requested)
                    session.DeferredFullRequest = null;
                continue;
            }

            var now = _gameTiming.RealTime;
            if (now < session.FullStateRequestCooldownEnd)
                continue;

            session.FullStateRequestCooldownEnd = now + FullStateRequestCooldown;
            ForceFullState(session);
        }

        // Figure out what chunks players can see and cache some chunk data.
        if (CullingEnabled)
        {
            GetVisibleChunks();
            ProcessVisibleChunks();
            PrepareComponentCandidates();
            PrepareCommonComponentStates();
        }
        else
        {
            ClearComponentCandidates();
            foreach (var session in _sessions)
                PrepareSessionViewData(session);
        }

    }

    internal void ProcessDisconnections(ServerTickTiming? timing = null)
    {
        var detailed = timing?.Collecting == true && timing.DetailLevel > 0;
        var started = detailed ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        WaitSendTask();
        if (detailed)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            timing!.RecordDetail("pvs.wait_send", now - started, _sessions.Length);
            started = now;
        }
        WaitLeaveTask();
        if (detailed)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            timing!.RecordDetail("pvs.wait_leave", now - started, _sessions.Length);
            started = now;
        }
        // The deletion job writes to session memory. Wait before freeing it below.
        if (_disconnected.Count > 0)
        {
            WaitDeletionTask();
            if (detailed)
                timing!.RecordDetail("pvs.wait_deletion", System.Diagnostics.Stopwatch.GetTimestamp() - started, _disconnected.Count);
        }
        timing?.Mark(ServerTickTiming.Phase.PvsWaitPrevious);
        foreach (var session in _sessions)
        {
            if (!session.Timing.Measured)
                continue;
            timing?.RecordPvs(in session.Timing);
            session.Timing = default;
        }
        timing?.RecordPvsReplay(_replayTiming);
        _replayTiming = 0;

        foreach (var session in _disconnected)
        {
            if (PlayerData.Remove(session, out var pvsSession))
            {
                ClearSendHistory(pvsSession);
                FreeSessionDataMemory(pvsSession);
            }
        }
        _disconnected.Clear();

        // Process a bounded amount at the existing send/leave barrier. Do
        // not wait for outstanding retirement work solely to reclaim pages.
        if (_retiredPages.Count != 0 && TryFinishDeletionTask(0))
            TrimRetiredPages();
    }

    private WaitHandle? _sendTask;

    private void WaitSendTask()
    {
        _sendTask?.WaitOne();
        _sendTask = null;
    }

    private void WaitLeaveTask()
    {
        _leaveTask?.WaitOne();
        _leaveTask = null;
    }

    private void WaitDeletionTask() => TryFinishDeletionTask(Timeout.Infinite);

    private bool TryFinishDeletionTask(int timeout)
    {
        if (_deletionTask != null && !_deletionTask.WaitOne(timeout))
            return false;

        _deletionTask = null;
        _deletionJob.Sessions.Clear();
        return true;
    }

    internal void CacheSessionData(ICommonSession[] players)
    {
        _serializationSessions.Clear();
        Array.Resize(ref _sessions, players.Length);
        for (var i = 0; i < players.Length; i++)
        {
            _sessions[i] = GetOrNewPvsSession(players[i]);
            _serializationSessions.Add(_sessions[i]);
        }
    }

    private void AfterSerializeStates()
    {
        CleanupDirty();

        if (_oldestAck == GameTick.MaxValue.Value)
        {
            // There were no connected players?
            // In that case we just clear all deletion history.
            CullDeletionHistory(GameTick.MaxValue);
            _lastOldestAck = GameTick.Zero;
            return;
        }

        if (_oldestAck == _lastOldestAck.Value)
            return;

        _lastOldestAck = new(_oldestAck);
        CullDeletionHistory(_lastOldestAck);
    }
}

[ByRefEvent]
public struct ExpandPvsEvent(ICommonSession session, int mask)
{
    public readonly ICommonSession Session = session;

    /// <summary>
    /// List of entities that will get added to this session's PVS set. This will still respect visibility masks.
    /// </summary>
    public List<EntityUid>? Entities;

    /// <summary>
    /// List of entities that will get added to this session's PVS set. Unlike <see cref="Entities"/> this will also
    /// recursively add all children of the given entity. This will still respect visibility masks.
    /// </summary>
    public List<EntityUid>? RecursiveEntities;

    /// <summary>
    /// Visibility mask to use when adding entities. Defaults to the usual visibility mask for that client.
    /// </summary>
    /// <remarks>
    /// Note that this mask will affect all global & session overrides from <see cref="PvsOverrideSystem"/> for this
    /// client, not just the entities in <see cref="Entities"/> and <see cref="RecursiveEntities"/>.
    /// </remarks>
    public int VisMask = mask;
}
