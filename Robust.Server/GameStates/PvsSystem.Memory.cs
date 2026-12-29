using System.Runtime.CompilerServices;
using Robust.Server.Diagnostics;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    private void CollectMemoryCounters(MemoryDiagnosticCounters counters)
    {
        // Only game-thread-owned counts. Never join jobs or inspect mutable serialization buffers.
        counters.Add("pvs.sessions", PlayerData.Count);
        counters.Add("pvs.deletions", _deletionHistory.Count);
        counters.Add("pvs.deletion_capacity", _deletionHistory.Capacity);
        counters.Add("pvs.assigned_entities", _assignedEntityCount);
        counters.Add("pvs.pending_returns", _pendingReturns.Count);
        counters.Add("pvs.retired_pages_pending", _retiredPages.Count);
        counters.Add("pvs.incoming_returns", _incomingReturns.Count);
        counters.Add("pvs.metadata_native_bytes", (long)(_metadataMemory?.CurrentSize ?? 0) * Unsafe.SizeOf<PvsMetadata>());
        long sessionLogicalBytes = 0, sessionPages = 0;
        var sampled = 0;
        foreach (var session in PlayerData.Values)
        {
            if (sampled++ >= 256) break;
            sessionLogicalBytes += (long)session.DataMemory.CurrentSize * Unsafe.SizeOf<PvsData>();
            sessionPages += session.DataMemory.AllocatedPageCount;
        }
        counters.Add("pvs.sampled_session_native_bytes", 0);
        counters.Add("pvs.sampled_session_logical_bytes", sessionLogicalBytes);
        counters.Add("pvs.sampled_session_page_payload_bytes",
            sessionPages * PvsSessionMemory.EntriesPerPage * Unsafe.SizeOf<PvsData>());
        counters.Add("pvs.session_sample_partial", PlayerData.Count > 256 ? 1 : 0);
        long added = 0, dirty = 0;
        for (var index = 0; index < DirtyBufferSize; index++)
        {
            added += _addEntities[index]?.Count ?? 0;
            dirty += _dirtyEntities[index]?.Count ?? 0;
        }
        counters.Add("pvs.added_history_entries", added);
        counters.Add("pvs.dirty_history_entries", dirty);
    }
}
