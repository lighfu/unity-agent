using System.Collections;
using System.Diagnostics;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.SDK;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    public static class ToolResultTools
    {
        [AgentTool(@"Read another page of a saved Unity tool result without executing the original tool again.
Use resultId and page.nextOffset from a paged result. offset counts textSegments, not source objects.
limit defaults to 50 segments (1..200); maxChars defaults to 8192 (1024..32768).
Pages contain exact text fragments. Concatenate text from offset 0 onward to reconstruct the full result;
parse an original JSON result only after joining all fragments. Newlines and Unicode boundaries are preserved.
A snapshot contains only data collected under the original tool's filters, depth and source-row limits;
those native controls are independent of this output page budget.
Snapshots expire 15 minutes after creation, can be evicted for capacity, and are cleared by domain reload.
Unknown/expired IDs return an error; do not repeat a modifying tool to retrieve its output.
Images remain on the original call's response; this tool retrieves saved text only.", Risk = ToolRisk.Safe)]
        public static string ReadUnityToolResultPage(string resultId, int offset = 0,
            int limit = ToolResultPager.DefaultLimit, int maxChars = ToolResultPager.DefaultMaxChars)
        {
            return ToolResultPager.ReadPage(resultId, offset, limit, maxChars);
        }

        /// <summary>
        /// The main-thread fallback of GetToolCallResult (#37), used by the in-editor agent and seen by
        /// DescribeUnityTool. Over MCP the call is answered off the main thread by ListenerThreadTools,
        /// so it works while Unity is busy with the very call being asked about.
        /// </summary>
        [AgentTool(@"Read the state and result of an earlier MCP tool call by callId, including calls whose caller timed out, gave up, or detached (ExecuteUnityTool detachAfterSeconds).
States: queued, running, succeeded, failed, timed_out_then_succeeded, timed_out_then_failed, cancelled_before_start, lost_on_reload.
Without callId, lists recent calls newest first (callId, tool, state, elapsed). Use this when the client cut the call off before a callId arrived.
waitSeconds: block up to this long for the call to finish (default 0, capped at 50 so it beats client timeouts).
Results of the last 64 calls are kept in memory (size-capped). A domain reload drops result texts but keeps each call's final state; calls queued or running at the reload report lost_on_reload. After a reload, check here before re-running.
Long results are paged; continue with ReadUnityToolResultPage. An image result is attached again.
Answered off the main thread over MCP, so it works while Unity is busy.
Never re-run a modifying tool to recover its output; check here first.", Risk = ToolRisk.Safe)]
        public static IEnumerator GetToolCallResult(string callId = "", int waitSeconds = 0)
        {
            string id = (callId ?? "").Trim();
            int wait = ClientWait.Clamp(waitSeconds, "waitSeconds", "Call GetToolCallResult again to keep waiting.", out string note);
            if (id.Length > 0 && wait > 0)
            {
                // Poll once per editor tick: the call being waited on may need this same main thread.
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < wait * 1000L && ToolCallLedger.IsPending(id))
                    yield return null;
            }

            var answer = ToolCallLedger.Lookup(id, 0);
            if (answer.ImageBytes != null) SceneViewTools.SetPendingImage(answer.ImageBytes, answer.ImageMimeType, false);
            yield return note != null && id.Length > 0 ? answer.Text + "\n" + note : answer.Text;
        }
    }
}
