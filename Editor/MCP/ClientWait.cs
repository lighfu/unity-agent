using System;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// The one place that bounds how long a single tool call may block waiting (#33).
    ///
    /// Touches no Unity API: the listener-thread paths (GetJobResult, GetVRChatBuildTestResult,
    /// GetVRChat*UploadResult) call it too, and the regression harness compiles it directly.
    /// </summary>
    internal static class ClientWait
    {
        /// <summary>
        /// Upper bound for any tool call that blocks waiting. MCP clients abandon a call at about
        /// 60 s (Claude Code: exactly 60.0 s), and the Bridge then drops the late reply as an
        /// orphan, so the caller sees a timeout for work that actually finished. 50 s leaves room
        /// for the reply to travel. Longer work is done by calling again.
        /// </summary>
        internal const int MaxSeconds = 50;

        /// <summary>
        /// Clamps a requested wait to <paramref name="budget"/> (default <see cref="MaxSeconds"/>)
        /// and, when it had to, explains the cut in <paramref name="note"/> so the caller can adjust
        /// its next call. A negative request waits 0 s without a note. Pure and thread-safe.
        /// </summary>
        internal static int Clamp(int requested, string parameter, string continueHint, out string note,
                                  int budget = MaxSeconds)
        {
            budget = Math.Max(0, budget);
            int used = Math.Max(0, Math.Min(requested, budget));
            note = requested > budget
                ? $"note: {parameter}={requested} was capped at {used} s (MCP clients give up on a call after about 60 s, " +
                  $"so one call never waits longer than {MaxSeconds} s). {continueHint}".TrimEnd()
                : null;
            return used;
        }
    }
}
