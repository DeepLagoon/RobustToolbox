using Robust.Shared.Console;
using Robust.Shared.Player;

namespace Robust.Server.Console
{
    /// <summary>
    /// The server console shell that executes commands.
    /// </summary>
    [NotContentImplementable]
    public interface IServerConsoleHost : IConsoleHost
    {
        /// <summary>
        /// Player responsible for the synchronously executing command, including sudo.
        /// Null outside command execution or for commands from the server console.
        /// </summary>
        ICommonSession? ExecutingSession { get; }

        /// <summary>
        /// True while executing a console command, including commands from the server console without a session.
        /// This context is synchronous and is restored after nested commands and exceptions.
        /// </summary>
        bool IsExecutingCommand { get; }

        /// <summary>
        /// Initializes the ConsoleShell service.
        /// </summary>
        void Initialize();
    }
}
