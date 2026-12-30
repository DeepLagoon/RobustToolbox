using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Robust.Shared.Collections;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

/// <summary>
/// Class for storing session specific PVS data.
/// </summary>
internal sealed class PvsSession(ICommonSession session, PvsSessionMemory memoryRegion)
{
    public PvsSessionTiming Timing;
    public bool QueuedAck;
    public Dictionary<ushort, PvsComponentTiming>? ComponentTimings;
#if DEBUG
    public HashSet<NetEntity> ToSendSet = new();
#endif

    public readonly ICommonSession Session = session;

    public readonly PvsSessionMemory DataMemory = memoryRegion;

    public INetChannel Channel => Session.Channel;

    /// <summary>
    /// All entities that this session saw during the last <see cref="PvsSystem.DirtyBufferSize"/> ticks.
    /// </summary>
    public readonly OverflowDictionary<GameTick, List<PvsIndex>> PreviouslySent = new(PvsSystem.DirtyBufferSize);

    /// <summary>
    /// <see cref="PreviouslySent"/> overflow in case a player's last ack is more than
    /// <see cref="PvsSystem.DirtyBufferSize"/> ticks behind the current tick.
    /// </summary>
    public (GameTick Tick, List<PvsIndex> SentEnts)? Overflow;

    /// <summary>
    /// The client's current visibility mask.
    /// </summary>
    public int VisMask;

    /// <summary>
    /// The list that is currently being prepared for sending.
    /// </summary>
    public List<PvsIndex>? ToSend;
    public int PreviousVisibleCount;

    /// <summary>
    /// Visibility on the previous serialized tick and the tick of the outgoing leave message.
    /// Transport deferrals may span many ticks and allow old entity slots to be reused.
    /// </summary>
    public (GameTick PreviousTick, GameTick ToTick, List<PvsIndex> PreviouslySent)? LastSent;

    /// <summary>
    /// Visible chunks, sorted by proximity to the client's viewers.
    /// </summary>
    public readonly List<(PvsChunk Chunk, float ChebyshevDistance)> Chunks = new();

    /// <summary>
    /// Unsorted set of visible chunks. Used to construct the <see cref="Chunks"/> list.
    /// </summary>
    public readonly HashSet<PvsChunk> ChunkSet = new();

    /// <summary>
    /// Squared distance ta all of the visible chunks.
    /// </summary>
    public readonly List<float> ChunkDistanceSq = new();

    /// <summary>
    /// The client's current eyes/viewers.
    /// </summary>
    public Entity<TransformComponent, EyeComponent?>[] Viewers
        = Array.Empty<Entity<TransformComponent, EyeComponent?>>();

    // Reused on the next preparation, never retained across an active serialization job.
    public PvsViewerData[] ViewerData = Array.Empty<PvsViewerData>();
    public int ViewerMask = EyeComponent.DefaultVisibilityMask;

    /// <summary>
    /// If true, the client has explicitly requested a full state. Unlike the first state, we will send them all data,
    /// not just data that cannot be implicitly inferred from entity prototypes.
    /// </summary>
    public bool RequestedFull = false;

    /// <summary>
    /// Preserve explicit full-state intent for entries deferred beyond the first resync packet.
    /// Cleared per entity by its real ACK, rather than by sending the first packet.
    /// </summary>
    public GameTick FullResyncTick;

    // Several reliable full snapshots may be on the wire at once. They
    // replace all previous state, so an ACK for any retained full snapshot
    // needs deletion history only from the tick of that snapshot onwards.
    private GameTick _firstUnacknowledgedFull;
    public GameTick FullHistoryFloor { get; private set; }

    // Serialization is joined before the game thread dispatches the next ACK.
    public void TrackFullHistory(uint tickRate)
    {
        if (LastReceivedAck >= PendingSnapshotTick || !RequestedFull && LastReceivedAck != GameTick.Zero)
        {
            if (_firstUnacknowledgedFull != GameTick.Zero)
            {
                _firstUnacknowledgedFull = GameTick.Zero;
                FullHistoryFloor = GameTick.Zero;
            }
            return;
        }

        // PendingSnapshotTick advances only after actual transport admission.
        // In particular, never retire the last usable full while a link is blocked.
        if (_firstUnacknowledgedFull == GameTick.Zero)
            _firstUnacknowledgedFull = PendingSnapshotTick;

        var window = 120u * tickRate;
        if (PendingSnapshotTick.Value - _firstUnacknowledgedFull.Value >= window)
        {
            var floor = PendingSnapshotTick - window;
            if (floor > FullHistoryFloor)
                FullHistoryFloor = floor;
        }
    }

    public GameTick RetainHistorySince(GameTick baseline)
        => baseline < FullHistoryFloor ? FullHistoryFloor : baseline;

    /// <summary>
    /// The earliest time the client may request another full state.
    /// </summary>
    public TimeSpan FullStateRequestCooldownEnd;

    // Server tick of the latest request coalesced behind the rate limit or an in-flight full.
    public GameTick? DeferredFullRequest;

    /// <summary>
    /// List of entity states to send to the client.
    /// </summary>
    public readonly List<EntityState> States = new();

    /// <summary>
    /// Information about the current number of entities that are being sent to the player this tick. Used to enforce
    /// pvs budgets.
    /// </summary>
    public PvsBudget Budget;

    // Bounded, per-recipient state baselines for visible updates deferred by the
    // optional update budget. Never shared with other recipients or the replay.
    public readonly Dictionary<PvsIndex, PendingPvsUpdate> PendingUpdates = new();
    public readonly PvsGridTransfer Grids = new();
    public int DeferredUpdates;
    public bool SuppressUpdateBudget;

    /// <summary>
    /// <see cref="PvsBudget.EnteringSent"/> from the last state sent to this player.
    /// </summary>
    public int LastEnteringSent;
    public int LastWireBytes;
    public int DiagnosticId;
    public long LastGameStateAckTimestamp;
    public long PendingSnapshotTimestamp;
    public PvsAdmissionRetry AdmissionRetry;

    /// <summary>
    /// The tick of the last acknowledged game state.
    /// </summary>
    public GameTick LastReceivedAck;

    /// <summary>
    /// Tick of the previous state generated for this session. Deferred transport ticks do not
    /// advance visibility history or make already visible entities consume the entry budget again.
    /// </summary>
    public GameTick LastSerializedTick;

    /// <summary>
    /// Latest initial or bulk reliable snapshot that is waiting for a real ACK.
    /// Transport pacing must not change the acknowledgement or delta baseline.
    /// </summary>
    public GameTick PendingSnapshotTick;

    /// <summary>
    /// Fallback retry deadline for an unacknowledged bulk snapshot. This also
    /// covers large creation deltas after the lobby has already been acknowledged.
    /// </summary>
    public GameTick SnapshotRetryTick;

    // Only the first send in an unacknowledged series gets a shorter retry after transport drain.
    public GameTick? EarlySnapshotRetryTick;

    // Arrival time is distinct from the tick being acknowledged. A high-latency
    // recipient can still be making steady progress through every sent state.
    public GameTick LastAckProgressTick;
    public GameTick LastRecoverySend;

    // A large unreliable delta needs every fragment before it can be acknowledged.
    // Give a stalled recipient one reliable copy before the visibility ring rolls
    // over. Keep sending ordinary deltas in the meantime, and never stack early
    // copies while the previous one is unacknowledged. The normal force threshold
    // and paced retries still cover lost game-state ACKs and small updates.
    public bool NeedsEarlyRecovery(GameTick now, uint tickRate)
    {
        const int largeDelta = 12 * 1024;
        const uint lag = 12;
        return LastWireBytes >= largeDelta && LastWireBytes < MsgState.BulkStateThreshold &&
               LastReceivedAck != GameTick.Zero && LastReceivedAck >= LastRecoverySend &&
               LastReceivedAck >= PendingSnapshotTick && LastAckProgressTick != GameTick.Zero &&
               now >= LastReceivedAck + lag && now >= LastAckProgressTick + Math.Max(1u, (tickRate + 3) / 4);
    }

    public bool WaitingForRecovery(GameTick now, uint tickRate, int forceAckThreshold)
    {
        return LastReceivedAck < LastRecoverySend && !RequestedFull &&
               now > LastReceivedAck + (uint) forceAckThreshold &&
               now < LastRecoverySend + Math.Max(1u, (tickRate + 3) / 4);
    }

    /// <summary>
    /// Start tick for the time window of data that has to be sent to this player.
    /// </summary>
    public GameTick FromTick;

    // TODO PVS support this properly. I.e., add a command, and remove from _seenAllEnts
    public bool DisableCulling;

    /// <summary>
    /// List of entities that have left the player's view this tick.
    /// </summary>
    public readonly List<NetEntity> LeftView = new();

    /// <summary>
    /// List of chunk entities that have left the player's view this tick.
    /// </summary>
    public readonly List<NetEntity> LeftViewChunkEntities = new();

    public readonly List<SessionState> PlayerStates = new();
    // Owned by this session and cleared only after its game state has been serialized.
    public readonly List<NetEntity> Deletions = new();
    public uint LastMessage;
    public uint LastInput;

    /// <summary>
    /// The serialized game state object.
    /// </summary>
    public MemoryStream? StateStream;

    // Serialization and sending never overlap for the same session. Retain at most
    // one ordinary RMS block; multi-block snapshots go back to the shared pool.
    private MemoryStream? _idlePayload;

    internal MemoryStream RentPayload()
    {
        var stream = _idlePayload;
        _idlePayload = null;
        return stream ?? RobustMemoryManager.GetMemoryStream();
    }

    internal void ReturnPayload(MemoryStream stream)
    {
        if (stream.Capacity > 128 * 1024 || _idlePayload != null)
        {
            stream.Dispose();
            return;
        }

        stream.SetLength(0);
        stream.Position = 0;
        _idlePayload = stream;
    }

    internal void ClearPayloads()
    {
        StateStream?.Dispose();
        StateStream = null;
        _idlePayload?.Dispose();
        _idlePayload = null;
    }

    /// <summary>
    /// Whether we should force reliable sending of the <see cref="MsgState"/>.
    /// </summary>
    public bool ForceSendReliably { get; set; }

    /// <summary>
    /// Clears all stored game state data. This should only be used after the game state has been serialized.
    /// </summary>
    public void ClearState()
    {
        PlayerStates.Clear();
        Deletions.Clear();
        Chunks.Clear();
        ChunkSet.Clear();
        States.Clear();
    }
}

/// <summary>
/// Class for storing session-specific information about when an entity was last sent to a player.
/// </summary>
/// <remarks>
/// Size is padded to 16 bytes so
/// </remarks>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsData
{
    /// <summary>
    /// Tick at which this entity was last sent to a player.
    /// </summary>
    public GameTick LastSeen;

    /// <summary>
    /// Tick at which an entity last left a player's PVS view.
    /// </summary>
    public GameTick LastLeftView;

    /// <summary>
    /// Stores the last tick at which a given entity was acked by a player. Used to avoid re-sending the whole entity
    /// state when an item re-enters PVS. This is only the same as the player's last acked tick if the entity was
    /// present in that state.
    /// </summary>
    public GameTick EntityLastAcked;

    /// <summary>Uses the remaining four padding bytes; deferring an entry must not defer it forever.</summary>
    public GameTick ByteDeferredTick;
}

/// <summary>
/// Specialized struct with the same size as <see cref="PvsData"/> that is used to store metadata in the pinned PVsData array
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsMetadata
{
    /// <summary>
    /// Tick at which this entity was last sent to a player.
    /// </summary>
    public NetEntity NetEntity;

    public GameTick LastModifiedTick;

    // TODO PVS maybe store as int?
    // Theres extra space anyways, and the mask checks always need to convert to an int first, so it'd probably be faster too.
    public ushort VisMask;
    private byte _flags;

    /// <summary>
    /// Flag for whether this entity is a chunk entity and should we special-case its detachment.
    /// </summary>
    public bool IsChunkEntity
    {
        get => (_flags & 0x80) != 0;
        set => _flags = value ? (byte) (_flags | 0x80) : (byte) (_flags & ~0x80);
    }

    public EntityLifeStage LifeStage
    {
        get => (EntityLifeStage) (_flags & 0x7F);
        set => _flags = (byte) (((byte) value & 0x7F) | (_flags & 0x80));
    }

    // Shares the final four bytes with NextFree while the slot is unused.
    // A delayed ACK must never establish a baseline for a new occupant.
    public GameTick AssignedAt;

    // Both delayed ACKs and leave messages refer to the occupant at the time of the snapshot.
    public readonly bool MatchesSnapshot(GameTick tick) => NetEntity != NetEntity.Invalid && AssignedAt <= tick;

    [Conditional("DEBUG")]
    public void Validate(MetaDataComponent comp)
    {
        DebugTools.AssertEqual(NetEntity, comp.NetEntity);
        DebugTools.AssertEqual(VisMask, comp.VisibilityMask);
        DebugTools.Assert(LifeStage == comp.EntityLifeStage);
        DebugTools.Assert(LastModifiedTick == comp.EntityLastModifiedTick || LastModifiedTick.Value == 0);
    }
}

[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsMetadataFreeLink
{
#if DEBUG
    static unsafe PvsMetadataFreeLink()
    {
        DebugTools.Assert(sizeof(PvsMetadataFreeLink) == sizeof(PvsMetadata));
    }
#endif

    public int Pad0;
    public int Pad1;
    public int Pad2;
    // We offset the NextFree to be at the end of the struct.
    // AssignedAt is only meaningful for an occupied slot.
    public PvsIndex NextFree;
}

/// <summary>Server-side eye inputs shared by chunk selection and state construction for one send batch.</summary>
internal readonly record struct PvsViewerData(MapCoordinates Coordinates, float Scale, float Range, EntityUid? Map);

/// <summary>Information about entities being sent this tick, used to enforce PVS budgets.</summary>
internal struct PvsBudget
{
    public int NewLimit;
    public int EnterLimit;
    public int EntryBytesLimit;
    public long EntryBytes;
    public bool EntryBytesExhausted;
    public int DirtyCount;
    public int EnterCount;
    public int NewCount;

    /// <summary>
    /// Most entering entities the client can have unacknowledged at once. Entering entities are resent in every state
    /// until the client acks one containing them, so without this a burst of them grows states with the client's ping.
    /// </summary>
    public int UnackedEnterLimit;

    /// <summary>
    /// Entering entities sent in the previous state. Those that are still unacknowledged get resent this tick.
    /// </summary>
    public int UnackedEnterCarried;

    /// <summary>
    /// Entering entities sent so far this tick, including resends.
    /// </summary>
    public int EnteringSent;
}
