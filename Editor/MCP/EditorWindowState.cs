using System;
using System.Globalization;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// Whether the Unity editor window is in front, behind another application, or minimized (#38).
    /// A backgrounded or minimized editor has been observed to tick slowly or not at all, which looks
    /// exactly like a domain reload, an import or a wedged tool from the outside. GetEditorState reports
    /// this so an agent can tell those apart.
    ///
    /// Read live from the OS, never from Unity, so it is safe on the MCP listener thread and the Bridge
    /// reader thread while the main thread is stuck. No UnityEditor / UnityEngine dependency, so the
    /// Core regression harness links this file directly (and exercises the non-Windows path of Read).
    ///
    /// Nothing here changes focus. BringUnityToForeground does that, and it takes the user's focus,
    /// so the hints below only recommend it (or asking the user); they never call it.
    /// </summary>
    internal static class EditorWindowState
    {
        public const string Foreground = "foreground";
        public const string Background = "background";
        public const string Minimized = "minimized";
        public const string Unknown = "unknown";

        /// <summary>
        /// Live window state. "unknown" outside Windows (BringUnityToForeground is Windows-only too) and
        /// whenever the window cannot be identified — never a guessed "foreground".
        /// </summary>
        public static string Read()
        {
#if UNITY_EDITOR_WIN
            try
            {
                Tools.WindowCaptureNative.ReadUnityWindowFocus(
                    out bool foregroundKnown, out bool foregroundIsUnity,
                    out bool mainWindowResolved, out bool mainWindowMinimized,
                    MainThreadWatchdog.CachedMainWindow);
                return Classify(true, foregroundKnown, foregroundIsUnity, mainWindowResolved, mainWindowMinimized);
            }
            catch
            {
                return Unknown;
            }
#else
            return Unknown;
#endif
        }

        /// <summary>
        /// Pure classification of the raw OS readings, in priority order:
        /// a window of this process in front wins (even if the main window is minimized or could not be
        /// resolved, e.g. a floating EditorWindow or a modal has focus); then the main window must be
        /// known; a minimized main window is "minimized" even when the foreground window is unreadable
        /// (locked workstation, secure desktop); "background" needs a readable foreground window that
        /// belongs to another process.
        /// </summary>
        public static string Classify(bool supported, bool foregroundKnown, bool foregroundIsUnity,
                                      bool mainWindowResolved, bool mainWindowMinimized)
        {
            if (!supported) return Unknown;
            if (foregroundKnown && foregroundIsUnity) return Foreground;
            if (!mainWindowResolved) return Unknown;
            if (mainWindowMinimized) return Minimized;
            return foregroundKnown ? Background : Unknown;
        }

        /// <summary>True for the two states that may slow or stop the main thread.</summary>
        public static bool IsBehind(string state) => state == Background || state == Minimized;

        /// <summary>
        /// Verdict text for a main thread that has stopped ticking with no tool running while the window
        /// is behind. Null when the window is not behind. Hedged on purpose: the link between a
        /// backgrounded editor and missing ticks has been observed, not proven.
        /// </summary>
        public static string StallHint(string state, int stalledMs)
        {
            if (!IsBehind(state)) return null;
            string sec = (stalledMs / 1000.0).ToString("F1", CultureInfo.InvariantCulture);
            return $"the main thread has not ticked for {sec}s with no tool running, and the Unity window is {state}. " +
                   "A backgrounded or minimized editor may stop ticking, so that may be the cause " +
                   "(a domain reload, an import, or an operation started from the GUI are the other possibilities). " +
                   "Call BringUnityToForeground (Windows only; it takes the user's focus) or ask the user to bring Unity " +
                   "to the front, then check GetEditorState again.";
        }

        /// <summary>
        /// Suffix for a compiling / importing verdict while the window is behind. Starts with a space so
        /// it can be appended to the readiness reason. Null when the window is not behind.
        /// <paramref name="mainThreadFresh"/> says whether the main thread ticked recently (snapshot age
        /// under <c>MainThreadWatchdog.ReadyTickThresholdMs</c>). Only then can a queued PumpEditorUpdates
        /// (#39) call start, so only then is it offered first (it keeps the user's focus). A compiling /
        /// importing verdict can also come with a stale snapshot — a stalled compile or import behind a
        /// progress window ("busy" with compiling/importing: True), or the compilation-started event with
        /// no tick since — and then, as in StallHint, only foregrounding is recommended.
        /// </summary>
        public static string ProgressHint(string state, bool mainThreadFresh)
        {
            if (!IsBehind(state)) return null;
            string lead = $" The Unity window is {state}; compiling and importing may not progress while Unity is in the background. ";
            if (mainThreadFresh)
                return lead +
                       "If this does not finish, try PumpEditorUpdates first (keeps the user's focus); if it reports NOT ADVANCING " +
                       "or the call times out, call BringUnityToForeground (takes the user's focus) or ask the user to bring Unity to the front.";
            return lead +
                   "The main thread is not ticking right now, so a queued tool call (PumpEditorUpdates included) cannot start: " +
                   "call BringUnityToForeground (Windows only; it takes the user's focus) or ask the user to bring Unity to the front, " +
                   "then check GetEditorState again.";
        }

        /// <summary>
        /// Whether a verdict should carry <see cref="ProgressHint"/>: the readiness says compiling / importing,
        /// or the reported compiling / importing fields do. The second half matters for a stalled compile or
        /// import behind a progress window — readiness is then "busy" (the snapshot is stale and the progress
        /// window wins), yet the output still shows compiling/importing: True.
        /// </summary>
        public static bool WantsProgressHint(string readinessStatus, bool everPumped, bool compiling, bool importing)
            => readinessStatus == "compiling" || readinessStatus == "importing" || (everPumped && (compiling || importing));
    }
}
