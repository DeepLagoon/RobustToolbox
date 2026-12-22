using Robust.Shared.Player;
using Robust.Shared.Toolshed;

namespace Robust.Server.Console
{
    public interface IConGroupControllerImplementation : IPermissionController
    {
        /// <summary>
        /// Called once for an incoming player command before logging or parsing it.
        /// Completions, server-side commands and command permission queries never call this hook.
        /// </summary>
        bool AllowRemoteCommand(ICommonSession session, string command) => true;

        /// <summary>
        /// Classify a remote completion for logging only. Return a fixed warning code or null.
        /// Never return user input or perform moderation actions here.
        /// </summary>
        string? GetCompletionWarningCode(string command) => null;

        bool CanCommand(ICommonSession session, string cmdName);
        bool CanAdminPlace(ICommonSession session);
        bool CanScript(ICommonSession session);
        bool CanAdminMenu(ICommonSession session);
        bool CanAdminReloadPrototypes(ICommonSession session);
    }
}
