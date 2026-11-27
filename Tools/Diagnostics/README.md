# Server memory diagnostics

The engine service lives in the separate RobustToolbox fork. Station's optional `MemoryDiagnosticsSystem` supplies content counters and must be built against a fork revision containing this API. Update/review the engine revision together with that content change when releasing; this implementation does not update the Station gitlink. No shared/client protocol or client module changes are required.

These diagnostics are server-only. They do not change wire formats, client privileges, GC policy or gameplay.
Use the matching fork's `Robust.Server` when building Station. The Station engine gitlink must be reviewed/updated separately; copying this implementation into the embedded checkout is not supported.

## Level 1: continuous scalar summaries

`log.memory_diagnostics = 1` is the default. `0` disables collection. `log.memory_interval = 60` seconds (clamped to 10–3600).

`srv.memory` emits one `Memory diagnostic summary` at the interval: current managed usage, working set, allocated bytes/window, cumulative GC pause delta, last GC and latest blocking/background GC metadata, generation/LOH/POH sizes before/after GC, fragmentation, promotion, pinned objects, pending finalizers, memory load/limit, and bounded subsystem counts. GC-index fields identify repeated observations of the same collection. These are GC snapshots, not exact current live-object counts. Index 0 means no such GC has occurred yet.

Engine counts cover ECS registries, queued deletion and PVS retention/capacity/native-region bytes. Station adds round ID, apartment captures/gates/editor/return queues, LC rewards/outbox queues, and navigation request/portal queues. Counts are not retained-byte estimates. Native PVS regions are explicitly labelled native.

No entity/heap traversal, reflection walk, forced GC or synchronous disk write occurs in these summaries. One pending log report is allowed; slow sinks drop reports rather than accumulating memory. `capture_main_ms`, `capture_main_allocated_bytes`, `previous_worker_ms`, `reports_dropped` and `counters_dropped` expose observation costs/limits. Sources run on the game thread and must provide O(1) or strictly bounded scalars. Level 0 does not invoke them.

## Diagnostic tools (levels 2 and 3)

Install the pinned official Microsoft tools under the **same OS account** as the game process. For example, on Linux:

```sh
dotnet tool install dotnet-trace --version 10.0.750501 --tool-path /home/ss14/diagnostic-tools
dotnet tool install dotnet-dump --version 10.0.750501 --tool-path /home/ss14/diagnostic-tools
dotnet tool install dotnet-gcdump --version 10.0.750501 --tool-path /home/ss14/diagnostic-tools
```

Set absolute executable paths through `log.memory_trace_tool`, `log.memory_dump_tool`, `log.memory_gcdump_tool` if they are not on the game's PATH. No tools are silently installed or downloaded by the game. They inherit the process TMPDIR and account. The included tool manifest pins the same versions and supports `dotnet tool restore --tool-manifest Tools/Diagnostics/dotnet-tools.json` for operator use. The server expects an executable shim/path, not a manifest command string.

## Level 2: bounded EventPipe GC/allocation traces

```text
cvar log.memory_trace_interval 1800
cvar log.memory_trace_seconds 60
cvar log.memory_diagnostics 2
memdiag status
```

On entering level 2, a `gc-collect` trace starts at the next poll, then every 1800 seconds. `log.memory_trace_interval 0` disables automatic tracing. Trace duration is clamped to 5–300 seconds; nonzero automatic interval to 300–86400. Automatic attempts, including missing-tool failures, use the same interval. No GC is induced by trace collection.

Manual captures (set automatic interval to 0 first if using a manual capture immediately):

```text
memdiag trace gc 30
memdiag trace allocations 30
memdiag status
memdiag stop
```

`gc` uses `gc-collect`, 16 MiB lossy buffer, no method/assembly rundown. `allocations` uses `gc-verbose` with allocation sampling and rundown for stack resolution; it has higher overhead. Inspect `.nettrace` in PerfView/Visual Studio, especially GC reasons, suspension intervals, allocation types and sampled stacks. Allocation samples do not prove which owner retains old objects. Lossy buffering may omit events; do not treat a trace as a complete heap census.

Only one capture may run. Starts have a five-minute cooldown. A watchdog requests graceful trace termination on cancellation/time/size limits, then kills the collector after a five-second grace. Normal trace completion is managed by the tool duration. The nominal file limit is 64 MiB, checked every 250 ms (a burst/footer may overshoot). The newest eight trace files are retained. No unbounded process output is buffered. Timeout/cancellation/failure artifacts are marked incomplete in their JSON manifest and must not be treated as complete traces. Lowering the level requests cancellation; it does not restore/modify unrelated CVars.

## Level 3: explicitly confirmed heap snapshots

**Capturing a heap can suspend gameplay and page in substantial memory. `gcdump` deliberately forces a full GC. Do not schedule or auto-trigger these on an occupied main. A worker launch does not eliminate runtime pauses.**

```text
cvar log.memory_trace_interval 0
cvar log.memory_diagnostics 3
memdiag dump heap confirm-pause
# Or, explicitly accepting the forced full GC:
memdiag dump gcdump confirm-pause
memdiag status
```

Enabling level 3 alone never creates a heap snapshot. A physical writable user-data directory is required. Heap snapshots are never automatically deleted; collection refuses when two already exist. All diagnostic files share a 64 GiB budget; disk space is checked against max(heap, working set) + 512 MiB before a dump. This is a conservative estimate, not a guarantee of runtime/cgroup memory headroom or final file size. Collector timeout is 180 seconds (gcdump internal timeout 120). Cancellation cannot undo a runtime pause already in progress.

Artifacts are under `<user-data>/Diagnostics/Memory/`, with unique names and JSON manifests containing run/tick/PID, requested heap/working set, subsystem counters, outcome/exit code and bounded tool output. Linux directory/files are private to the game account on creation. Treat all artifacts as private: dumps may contain player data and credentials. Archive failed manifests and heap snapshots explicitly; the game refuses after 256 files rather than scanning an unbounded directory. Review the manifest when a tool is absent, access is denied, disk is full, or a file is incomplete.

## Offline heap analysis

Copy a dump away from production and use Python 3 plus the installed dotnet-dump:

```sh
python3 Tools/Diagnostics/analyze-memory.py after.dmp --tool /path/to/dotnet-dump
python3 Tools/Diagnostics/analyze-memory.py after.dmp --baseline before.dmp
python3 Tools/Diagnostics/analyze-memory.py after.dmp --type ApartmentSnapshot
python3 Tools/Diagnostics/analyze-memory.py after.dmp --object 00000123456789ab
```

`report.json` ranks types by shallow storage and optionally growth; `heap.txt` includes GC regions, handles and finalizers. `roots.txt` lists matching object addresses or fields and reference paths for a chosen address. Use the paths to identify actual owner collections and missing cleanup. Per-type sizes/`sizeof` are not exclusive retained sizes; shared graphs must not be counted multiple times. `.gcdump` graphs can instead be inspected in PerfView/Visual Studio. Compare snapshots at equivalent GC/round conditions and correlate with manifests/scalar counters.

Primary references: [dotnet-trace](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-trace), [dotnet-dump](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-dump), [gcdump pause warning](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-gcdump).
