using UnityEngine;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using System;
using System.Collections;
using System.IO;
using System.Text;

using AjisaiFlow.UnityAgent.SDK;
using AjisaiFlow.UnityAgent.Editor.MCP;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// Editor / Play mode の状態を観測するツール群。
    /// 「今 Edit か Play か」「compile 中か」などを判別するためのエージェント向け入口。
    /// </summary>
    public static class EditorStateTools
    {
        /// <summary>
        /// Just under the MCP transport's own bound: the server and the Bridge give up on a call at
        /// 120 s (AgentMCPServer.DefaultCallTimeoutMs). This is NOT a wait cap for tools — MCP
        /// clients stop listening long before 120 s. Use <see cref="MaxClientWaitSeconds"/> for any
        /// tool that blocks waiting (#33).
        /// </summary>
        internal const int MaxToolSeconds = 110;

        /// <summary>Upper bound for any tool call that blocks waiting (#33). See <see cref="ClientWait.MaxSeconds"/>.</summary>
        internal const int MaxClientWaitSeconds = ClientWait.MaxSeconds;

        /// <summary>
        /// Clamps a requested wait to the client's patience and explains a cut on a 'note:' line.
        /// See <see cref="ClientWait.Clamp"/>, which lives Unity-free so the harness can test it.
        /// </summary>
        internal static int ClampClientWait(int requested, string parameter, string continueHint, out string note,
                                            int budget = MaxClientWaitSeconds)
            => ClientWait.Clamp(requested, parameter, continueHint, out note, budget);

        [AgentTool(@"Report the current Unity Editor runtime state.
Use to distinguish Edit mode vs Play mode before running Play-mode-only tools
(e.g., GetAnimatorRuntimeParameterValue, GetContactRuntimeProximity).
Also reports compile / domain-reload / pause state so agents can avoid racing Unity.")]
        public static string GetPlayModeState()
        {
            bool isPlaying = EditorApplication.isPlaying;
            bool isPaused = EditorApplication.isPaused;
            bool isCompiling = EditorApplication.isCompiling;
            bool isUpdating = EditorApplication.isUpdating;
            bool willChange = EditorApplication.isPlayingOrWillChangePlaymode;

            string mode;
            if (isPlaying && isPaused) mode = "Play (paused)";
            else if (isPlaying) mode = "Play";
            else if (willChange) mode = "Entering Play";
            else mode = "Edit";

            var scene = EditorSceneManager.GetActiveScene();

            var sb = new StringBuilder();
            sb.AppendLine($"PlayModeState: {mode}");
            sb.AppendLine($"  isPlaying: {isPlaying}");
            sb.AppendLine($"  isPaused: {isPaused}");
            sb.AppendLine($"  isCompiling: {isCompiling}");
            sb.AppendLine($"  isUpdating: {isUpdating}");
            sb.AppendLine($"  isPlayingOrWillChangePlaymode: {willChange}");
            sb.AppendLine($"  Time.timeScale: {Time.timeScale.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}");
            if (isPlaying)
            {
                sb.AppendLine($"  Time.frameCount: {Time.frameCount}");
                sb.AppendLine($"  Time.realtimeSinceStartup: {Time.realtimeSinceStartup.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)}s");
            }
            sb.AppendLine($"  ActiveScene: {scene.name} ({scene.path})");
            sb.AppendLine($"  Scene.isDirty: {scene.isDirty}");
            return sb.ToString().TrimEnd();
        }

        [AgentTool(@"Cheap, always-answerable probe of what the editor is doing right now.
Answers the question a timeout cannot: is Unity waiting on a modal dialog, busy compiling,
grinding through a slow tool, or genuinely idle?

Unlike every other tool, this one is served WITHOUT waiting for the Unity main thread — the MCP
server answers it directly on the listener thread. That is deliberate: a modal dialog stops the
main thread entirely, so a tool that needed the main thread could never report a modal dialog.

The consequence is that compiling / importing / playMode come from a snapshot taken on the last
main-thread tick, not from this instant. 'snapshotAge' says how stale that is, and is itself the
most useful number here: an age of seconds means the main thread is blocked, whatever the
snapshot claims. An age near zero means the editor is healthy and the values are current.

modalDialog is read live from the OS, so it is accurate even while everything else is frozen.

windowState is also read live from the OS: foreground (a window of this Unity process has focus),
background, minimized, or unknown (not Windows, or the window could not be identified). A
backgrounded or minimized editor may tick slowly or not at all, so when the main thread stalls with
no tool running and windowState is background/minimized, the verdict says so. This tool never
changes focus itself; BringUnityToForeground does, and takes the user's focus.")]
        public static string GetEditorState()
        {
            MainThreadWatchdog.ReadSnapshot(
                out bool compiling, out bool importing, out bool playing, out bool paused,
                out string inFlightTool, out bool everPumped, out string autoRefresh);

            var readiness = MainThreadWatchdog.ReadReadiness();
            int stalledMs = readiness.MainThreadAgeMs ?? 0;
            bool hasModal = readiness.ModalDescription != null;
            // Live from the OS like modalDialog (#38): a backgrounded editor may stop ticking, and that
            // stall is otherwise indistinguishable from a reload, an import or a wedged tool.
            string windowState = EditorWindowState.Read();

            // A tick is scheduled ~100 Hz, so anything past a couple of hundred ms already means the
            // main thread is inside something. One second is a generous line between "a normal frame"
            // and "not answering".
            bool responding = everPumped && stalledMs < MainThreadWatchdog.ReadyTickThresholdMs && !hasModal;

            string playMode;
            if (!everPumped) playMode = "unknown (no main-thread tick observed yet)";
            else if (playing && paused) playMode = "Play (paused)";
            else if (playing) playMode = "Play";
            else playMode = "Edit";

            var sb = new StringBuilder();
            sb.AppendLine($"responding: {responding}");
            sb.AppendLine($"readiness: {readiness.Status}");
            sb.AppendLine($"snapshotAge: {(everPumped ? (stalledMs / 1000.0).ToString("F2", System.Globalization.CultureInfo.InvariantCulture) + "s" : "n/a")}");
            sb.AppendLine($"compiling: {(everPumped ? compiling.ToString() : "unknown")}");
            sb.AppendLine($"importing: {(everPumped ? importing.ToString() : "unknown")}");
            sb.AppendLine($"playMode: {playMode}");
            sb.AppendLine($"modalDialog: {readiness.ModalDescription ?? "(none)"}");
            sb.AppendLine($"windowState: {windowState}");
            sb.AppendLine($"inFlightTool: {inFlightTool ?? "(none)"}");
            sb.AppendLine($"autoRefresh: {autoRefresh ?? "unknown (not sampled yet)"}");
            // Auto-answer state travels with the editor state so an unattended run's log shows
            // both "a dialog was up" and "a rule pressed it" in the same place.
            int armed = ModalAutoAnswer.Snapshot().Count;
            sb.AppendLine($"autoAnswerRules: {armed} armed");
            sb.AppendLine($"lastAutoAnswer: {ModalAutoAnswer.LastAutoAnswer ?? "(none)"}");
            // A VRChat Build & Test holds the main thread with no tool in flight (the tool that
            // started it has already returned), which would otherwise read as an unexplained stall.
            string buildTest = VRChatBuildTestTools.DescribeRunningForEditorState();
            if (buildTest != null) sb.AppendLine($"vrchatBuildTest: {buildTest}");
            // Same for an upload job (#33): UploadVRChatAvatar / UploadVRChatWorld has returned its
            // jobId, and the SDK build that follows holds the main thread with no tool in flight.
            string upload = VRChatUploadTools.DescribeUploadForEditorState();
            if (upload != null) sb.AppendLine($"vrchatUpload: {upload}");

            sb.Append("verdict: ");
            if (readiness.Status == "dialog_wait")
            {
                sb.Append("a DIALOG is waiting for an answer. AnswerModalDialog(dryRun=true) shows its message and buttons, " +
                          "and AnswerModalDialog(button=...) presses a button.");
            }
            else if (readiness.Status == "compiling" || readiness.Status == "importing" ||
                     readiness.Status == "play_mode_transition" || hasModal || !everPumped)
            {
                sb.Append(readiness.Reason);
                if (EditorWindowState.WantsProgressHint(readiness.Status, everPumped, compiling, importing))
                {
                    // A stale snapshot (stalled compile/import behind a progress window, or the compilation
                    // event with no tick since) means a queued PumpEditorUpdates could not start.
                    bool mainThreadFresh = everPumped && stalledMs < MainThreadWatchdog.ReadyTickThresholdMs;
                    string progressHint = EditorWindowState.ProgressHint(windowState, mainThreadFresh);
                    if (progressHint != null) sb.Append(progressHint);
                }
            }
            else if (readiness.Status == "busy" && inFlightTool != null)
            {
                sb.Append($"the main thread is inside '{inFlightTool}'. This is a slow tool, not a wedge — wait for it. " +
                          "If it came over MCP, GetToolCallResult (no callId) lists it with its callId and state; do not run it again.");
            }
            else if (readiness.Status == "busy" && buildTest != null)
            {
                sb.Append("the main thread is inside the VRChat SDK Build & Test (vrchatBuildTest above). This is the build, not a wedge — " +
                          "GetVRChatBuildTestResult(waitSeconds=...) reports when it ends.");
            }
            else if (readiness.Status == "busy" && upload != null)
            {
                sb.Append("the main thread is inside the VRChat SDK build/upload (vrchatUpload above). This is the upload, not a wedge — " +
                          "GetVRChatAvatarUploadResult / GetVRChatWorldUploadResult (waitSeconds=...) reports when it ends.");
            }
            else if (readiness.Status == "busy" && everPumped && inFlightTool == null && buildTest == null && upload == null &&
                     stalledMs >= MainThreadWatchdog.ReadyTickThresholdMs && EditorWindowState.IsBehind(windowState))
            {
                // Hedged: the background/stall link has been observed, not proven. Recommend only —
                // BringUnityToForeground takes the user's focus, so it is never called from here.
                sb.Append(EditorWindowState.StallHint(windowState, stalledMs));
            }
            else
            {
                sb.Append(readiness.Reason ?? "idle and responsive.");
            }
            return sb.ToString();
        }

        /// <summary>
        /// Auto Refresh off is the reason a freshly written .cs file leaves isCompiling false
        /// forever: Unity never imports the file, so there is nothing to compile and nothing to
        /// wait for. Reported by both GetEditorState and WaitForCompilation because the symptom
        /// ("already idle") is indistinguishable from success unless you know this setting.
        ///
        /// 2021.2+ stores a tri-state mode; older editors a plain bool. Read whichever exists
        /// rather than assuming, and say "unknown" instead of guessing when neither is set.
        /// </summary>
        internal static string SampleAutoRefresh() => DescribeAutoRefresh();

        static string DescribeAutoRefresh()
        {
            try
            {
                if (EditorPrefs.HasKey("kAutoRefreshMode"))
                {
                    switch (EditorPrefs.GetInt("kAutoRefreshMode", 1))
                    {
                        case 0: return "DISABLED (Unity will not notice edited files on its own)";
                        case 2: return "enabled outside play mode";
                        default: return "enabled";
                    }
                }
                if (EditorPrefs.HasKey("kAutoRefresh"))
                    return EditorPrefs.GetBool("kAutoRefresh")
                        ? "enabled"
                        : "DISABLED (Unity will not notice edited files on its own)";
            }
            catch (Exception ex)
            {
                return $"unknown ({ex.GetType().Name})";
            }
            return "unknown";
        }

        [AgentTool(@"Block until Unity finishes compiling / importing, then report any errors that
appeared while waiting. Replaces polling GetPlayModeState and guessing from isCompiling.

timeoutSeconds: give up after this long (default 45) and report what state Unity is in.
  settleSeconds + timeoutSeconds is capped at 50 s, because MCP clients abandon a call at about
  60 s — a longer wait cannot deliver its result, it only leaves a coroutine polling after the
  caller has given up. When the value is cut, the result says so on a 'note:' line. Longer waits
  are done by calling again (settleSeconds:0) while the result still says TIMEOUT.

settleSeconds: before concluding 'nothing to wait for', keep watching this long for a compile to
  START (default 3, max 30). Both AssetDatabase.Refresh and CompilationPipeline.RequestScriptCompilation
  hand the actual start to a later editor tick, so a check on the first frame sees an idle editor and
  reports success while the compile is about to begin. Pass 0 for the pre-settle behaviour of
  deciding immediately. Time spent settling is reported separately and does not count against
  timeoutSeconds.

IMPORTANT — domain reload: if scripts actually recompile, Unity reloads the app domain and the MCP
bridge disconnects for several seconds. This call cannot survive that: it dies mid-wait and the
caller sees a dropped connection, not a result. That is a property of the editor, not a bug here.
The reliable pattern after editing scripts is:
  1. note the console index (GetConsoleLogs returns nextSinceIndex) and call RecordAssemblyBaseline
  2. trigger the work with RefreshAssetDatabase
  3. reconnect, then call CompareAssemblyBaseline (did the DLL actually get rebuilt?) and
     GetConsoleLogs(severity:'error', sinceIndex: <that index>)
Or do steps 1-3 in one call with ApplyScriptChanges: it returns RUNNING with a resumeId before the
reload, follows the compile across it, and gives one verdict (LOADED / COMPILE_FAILED / NOT_IMPORTED).
This tool is for the common case: confirming the editor is idle and clean before doing more work,
and waiting out an asset import that does not reload the domain.

assemblyName: also report where that assembly was loaded from and when it was built, so you can
  tell 'nothing needed compiling' apart from 'my new code is actually loaded'. Accepts a simple
  name with or without .dll (e.g. 'Assembly-CSharp-Editor'). Leave empty to report the two default
  script assemblies when they are loaded.

BEWARE 'Unity stayed idle': that is also what you get when Unity never noticed your edit — nothing
is compiling because nothing was imported. A backgrounded editor imports nothing on its own, and
with Auto Refresh off it does not import even on focus. This tool reports the Auto Refresh setting
and waits out a settle window for exactly that reason. If it still reports idle after you edited
scripts, make Unity notice them with RefreshAssetDatabase.")]
        public static IEnumerator WaitForCompilation(int timeoutSeconds = 45, string assemblyName = "", int settleSeconds = 3)
        {
            const int MaxSettleSeconds = 30;
            string settleNote = null;
            if (settleSeconds < 0) settleSeconds = 0;
            if (settleSeconds > MaxSettleSeconds)
            {
                settleNote = $"note: settleSeconds={settleSeconds} was capped at {MaxSettleSeconds} s (the maximum).";
                settleSeconds = MaxSettleSeconds;
            }
            if (timeoutSeconds <= 0) timeoutSeconds = 45;
            // One call must end before the MCP client gives up on it (#33): the settle window and
            // the wait share the 50 s budget, and a longer wait is a second call.
            timeoutSeconds = Math.Max(1, ClampClientWait(timeoutSeconds, "timeoutSeconds",
                "settleSeconds + timeoutSeconds must fit in 50 s; call WaitForCompilation again to keep waiting.",
                out string timeoutNote, MaxClientWaitSeconds - settleSeconds));
            string note = settleNote == null ? timeoutNote
                : timeoutNote == null ? settleNote
                : settleNote + "\n" + timeoutNote;

            int baseline = ConsoleTools.GetEntryCount();
            int sinceIndex = baseline > 0 ? baseline - 1 : -1;

            // Settle window: 予約されたコンパイルは次以降の tick で始まるので、最初のフレームで
            // idle を見ても「始まらない」ことの証明にはならない。ここで少し待ってから判定する。
            double settleStart = EditorApplication.timeSinceStartup;
            while (!EditorApplication.isCompiling && !EditorApplication.isUpdating
                   && EditorApplication.timeSinceStartup - settleStart < settleSeconds)
            {
                yield return null;
            }
            double settled = EditorApplication.timeSinceStartup - settleStart;

            double start = EditorApplication.timeSinceStartup;
            bool everBusy = false;
            bool timedOut = false;

            while (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                everBusy = true;
                if (EditorApplication.timeSinceStartup - start > timeoutSeconds)
                {
                    timedOut = true;
                    break;
                }
                yield return null;
            }

            double waited = EditorApplication.timeSinceStartup - start;
            var sb = new StringBuilder();
            if (note != null) sb.AppendLine(note);

            if (timedOut)
            {
                sb.AppendLine($"TIMEOUT after {waited:F1}s (limit {timeoutSeconds}s). Unity is still busy:");
                sb.AppendLine($"  isCompiling: {EditorApplication.isCompiling}");
                sb.AppendLine($"  isUpdating: {EditorApplication.isUpdating}");
                sb.Append("Call WaitForCompilation again (settleSeconds:0) to keep waiting, " +
                          "or check GetEditorState for a modal dialog.");
                yield return sb.ToString();
                yield break;
            }

            if (everBusy)
            {
                sb.AppendLine($"Compilation / import finished after {waited:F1}s ({(int)(waited * 1000)}ms)"
                    + (settled >= 0.05 ? $", having taken {settled:F1}s to start." : "."));
            }
            else if (settleSeconds > 0)
            {
                sb.AppendLine($"Unity stayed idle for the whole {settleSeconds}s settle window — nothing started compiling or importing.");
            }
            else
            {
                sb.AppendLine($"Unity was idle on the first frame (settleSeconds:0, so nothing was waited for) after {(int)(waited * 1000)}ms.");
            }

            string autoRefresh = DescribeAutoRefresh();
            sb.AppendLine($"autoRefresh: {autoRefresh}");
            if (!everBusy)
            {
                sb.AppendLine("  NOTE: idle does NOT mean your code is loaded. If you just edited scripts, Unity may simply");
                sb.AppendLine("  never have imported them — a backgrounded editor does not import on its own.");
                if (autoRefresh.StartsWith("DISABLED", StringComparison.Ordinal))
                    sb.AppendLine("  Auto Refresh is OFF, so it will not import even when the editor regains focus.");
                sb.AppendLine("  Call RefreshAssetDatabase to import them (it reports whether that started a compile).");
            }
            AppendAssemblyInfo(sb, assemblyName);

            if (sinceIndex < 0)
            {
                sb.Append("Console entry index unavailable — call GetConsoleLogs(severity:'error') to check for errors.");
                yield return sb.ToString();
                yield break;
            }

            string newErrors = ConsoleTools.GetConsoleLogs(
                severity: "error", maxEntries: 50, keyword: "", includeStackTrace: false, sinceIndex: sinceIndex);

            sb.AppendLine("--- new console errors since the wait began ---");
            sb.Append(newErrors);
            yield return sb.ToString();
        }

        /// <summary>
        /// Reports where an assembly was loaded from and when that file was written. This is the
        /// only reliable answer to "did my new code actually load" — isCompiling going false says
        /// a compile ended, not that the domain reloaded with the result, and after a reload the
        /// timestamp is the one thing that visibly changes.
        /// </summary>
        static void AppendAssemblyInfo(StringBuilder sb, string assemblyName)
        {
            string[] wanted = string.IsNullOrWhiteSpace(assemblyName)
                ? new[] { "Assembly-CSharp", "Assembly-CSharp-Editor" }
                : new[] { assemblyName.Trim() };
            bool explicitRequest = !string.IsNullOrWhiteSpace(assemblyName);

            foreach (string raw in wanted)
            {
                string name = raw.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                    ? raw.Substring(0, raw.Length - 4)
                    : raw;

                System.Reflection.Assembly found = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (string.Equals(asm.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        found = asm;
                        break;
                    }
                }

                if (found == null)
                {
                    // Silent for the defaults: a project with no loose scripts in Assets/ simply has
                    // no Assembly-CSharp, and saying so every call would be noise.
                    if (explicitRequest)
                        sb.AppendLine($"assembly '{name}': NOT LOADED (no such assembly in the current domain)");
                    continue;
                }

                string location;
                try { location = found.Location; }
                catch (NotSupportedException) { location = null; }   // dynamic assemblies throw

                if (string.IsNullOrEmpty(location))
                {
                    sb.AppendLine($"assembly '{name}': loaded, but has no file on disk (dynamic assembly)");
                    continue;
                }

                try
                {
                    var info = new FileInfo(location);
                    sb.AppendLine(info.Exists
                        ? $"assembly '{name}': {location}\n  built: {info.LastWriteTime:yyyy-MM-dd HH:mm:ss} ({(DateTime.Now - info.LastWriteTime).TotalSeconds:F0}s ago)"
                        : $"assembly '{name}': {location} (file no longer on disk — the domain is holding a deleted build)");
                }
                catch (Exception ex)
                {
                    sb.AppendLine($"assembly '{name}': {location} (timestamp unreadable: {ex.GetType().Name})");
                }
            }
        }

        [AgentTool(@"Force a Unity Editor domain reload (assembly reload).
Useful for testing InitializeOnLoad / [InitializeOnLoadMethod] behavior, clearing static field state,
verifying serialization survives a reload, or recovering from stale references.

mode:
  'reload' (default) — EditorUtility.RequestScriptReload(). Managed-only reload, no recompile.
                       Always takes effect; nothing needs to be dirty.
  'recompile'        — AssetDatabase.Refresh() (unless refreshFirst=false), then
                       CompilationPipeline.RequestScriptCompilation(). Recompile, then reload.

refreshFirst (default true, 'recompile' only): import changed files before asking for the compile.
  This matters far more than it sounds. RequestScriptCompilation only raises a flag — Unity compiles
  what it already knows is dirty, and a backgrounded editor has imported nothing, so without the
  refresh the request compiles nothing at all. Pass false only when you have just refreshed and want
  to avoid a second import; the result string then says plainly that no refresh was done and that
  the request may be a no-op.

This call cannot tell you whether a compile actually happened — it returns as soon as the request is
queued, and the compile plus domain reload outlive the connection. Bracket it with
RecordAssemblyBaseline / CompareAssemblyBaseline if you need proof. To import edited scripts and
confirm the new code is loaded in one call, use ApplyScriptChanges instead of mode 'recompile'.

Pass confirm=true to proceed. The MCP bridge will briefly disconnect during the reload, and
unsaved EditorWindow state that isn't [SerializeField] will be lost. Cannot run while in Play mode
or while Unity is already compiling/updating.")]
        public static string TriggerDomainReload(bool confirm = false, string mode = "reload", bool refreshFirst = true)
        {
            if (!confirm)
                return "Error: Dangerous operation - pass confirm=true to proceed. This will trigger a Unity domain reload and briefly disconnect the MCP bridge.";

            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
                return "Error: Cannot trigger domain reload while in Play mode. Exit Play mode first.";
            if (EditorApplication.isCompiling)
                return "Error: Unity is already compiling. Wait for compilation to finish.";
            if (EditorApplication.isUpdating)
                return "Error: Unity is already updating (asset import / domain reload in progress).";

            string normalized = (mode ?? "reload").Trim().ToLowerInvariant();
            switch (normalized)
            {
                case "reload":
                case "":
                    EditorUtility.RequestScriptReload();
                    return "Success: RequestScriptReload queued. Domain reload will start on the next editor tick. MCP bridge will briefly disconnect.";
                case "recompile":
                case "compile":
                {
                    string refreshNote;
                    if (refreshFirst)
                    {
                        // Refresh を前置しないと、バックグラウンドの Unity は編集を import しておらず
                        // dirty なファイルがゼロなので、RequestScriptCompilation は成功を返す no-op になる。
                        string refreshError = ScriptCompilationTools.TryRefreshNow();
                        if (refreshError != null)
                            return $"Error: AssetDatabase.Refresh() threw before the compile request ({refreshError}). Nothing was queued.";

                        // Refresh 自体がコンパイルを始めていることがある。その場合 RequestScriptCompilation は不要。
                        if (EditorApplication.isCompiling)
                            return "Success: AssetDatabase.Refresh() imported the changed files and compilation has already started; RequestScriptCompilation was unnecessary and was not called. The MCP bridge will disconnect when the compile ends and the domain reloads.";

                        refreshNote = "AssetDatabase.Refresh() ran first, so files edited outside the editor are now imported. ";
                    }
                    else
                    {
                        refreshNote = "refreshFirst=false: NO refresh was performed, so if Unity has not imported your edits nothing is dirty and this request does nothing — success below means 'the request was queued', not 'a compile will happen'. ";
                    }

                    CompilationPipeline.RequestScriptCompilation();
                    return "Success: " + refreshNote
                        + "RequestScriptCompilation queued; Unity starts the compile on a later editor tick and reloads the domain afterwards, briefly disconnecting the MCP bridge. This call cannot observe the outcome — confirm with CompareAssemblyBaseline, or next time use ApplyScriptChanges, which imports, follows the compile and reload, and returns one verdict.";
                }
                default:
                    return $"Error: Unknown mode '{mode}'. Expected 'reload' or 'recompile'.";
            }
        }
    }
}
