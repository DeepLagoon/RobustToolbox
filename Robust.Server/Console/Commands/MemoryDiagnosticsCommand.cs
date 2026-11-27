using Robust.Server.Diagnostics;
using Robust.Shared.Console;
using Robust.Shared.IoC;

namespace Robust.Server.Console.Commands;

internal sealed class MemoryDiagnosticsCommand : IConsoleCommand
{
    [Dependency] private ServerMemoryDiagnostics _memory = default!;
    public string Command => "memdiag";
    public string Description => "Memory diagnostic status, bounded GC traces, and explicitly confirmed heap snapshots.";
    public string Help => "memdiag status | stop | trace <gc|allocations> <5–300 seconds> | dump <heap|gcdump> confirm-pause. Dumps may suspend the game; gcdump forces a full GC. Requires log.memory_diagnostics 2 (trace) or 3 (dump).";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length == 1 && args[0] == "status") shell.WriteLine(_memory.Status);
        else if (args.Length == 1 && args[0] == "stop") shell.WriteLine(_memory.CancelCapture());
        else if (args.Length == 3 && args[0] == "trace" && args[1] is "gc" or "allocations" && int.TryParse(args[2], out var seconds))
            shell.WriteLine(_memory.StartCapture(args[1], seconds));
        else if (args.Length == 3 && args[0] == "dump" && args[1] is "heap" or "gcdump" && args[2] == "confirm-pause")
            shell.WriteLine(_memory.StartCapture(args[1], confirmPause: true));
        else shell.WriteError(Help);
    }
}
