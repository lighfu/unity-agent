using UnityEditor;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// Carries the MCP call ledger's metadata across a domain reload (#37), so GetToolCallResult can
    /// answer "lost on domain reload" for a call that was queued or running when the reload hit,
    /// and still list the calls that finished before it. Result payloads are not carried over.
    ///
    /// Runs on the main thread only (static constructor and beforeAssemblyReload). The order relative
    /// to the MCP bootstrap's own reload handler does not matter: an entry it aborted is exported as
    /// cancelled_before_start, an entry still in flight becomes lost_on_reload on import.
    /// </summary>
    [InitializeOnLoad]
    internal static class ToolCallLedgerReload
    {
        const string SessionKey = "UnityAgent.ToolCallLedger.v1";

        static ToolCallLedgerReload()
        {
            // Touch the ledger now so DomainLoadedUtc marks this load, not the first MCP call.
            ToolCallLedger.ImportAfterReload(SessionState.GetString(SessionKey, ""));
            SessionState.EraseString(SessionKey);
            AssemblyReloadEvents.beforeAssemblyReload += () =>
                SessionState.SetString(SessionKey, ToolCallLedger.ExportForReload());
        }
    }
}
