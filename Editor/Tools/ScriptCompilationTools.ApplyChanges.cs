using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;

using AjisaiFlow.UnityAgent.SDK;
using AjisaiFlow.UnityAgent.Editor.MCP;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// ApplyScriptChanges (#40): 基準を控える → Refresh → コンパイル → ドメインリロード → 判定、を 1 本にする。
    ///
    /// 難所は、コンパイルが成功すると Unity がドメインを入れ替え、ツールを走らせていた側が消えること。
    /// そこで実行の控え (run) を SessionState に置き、イベントの追跡は [InitializeOnLoadMethod] で
    /// ドメインごとに掛け直す。リロード後のドメインが控えから判定を組み立て、呼び出し側は resumeId で
    /// 取りに来る。待っている呼び出しがあるときは、コンパイル成功の直後にリロードを短く止めて
    /// (LockReloadAssemblies) RUNNING を返そうとする。ただし compilationFinished の時点で Unity が
    /// すでにリロードに入っていることが多く、そのときは止まらずに呼び出しが -32003 で切れる。
    /// 止めた分は beforeAssemblyReload で必ず返す。返さずにドメインが入れ替わると、Unity 側の回数だけが
    /// 残り、以後このエディタは二度とリロードしない (0.18.0-alpha.3 で起きた)。
    ///
    /// 控えは RecordAssemblyBaseline の枠 (BaselineKey) とは別のキーに置く。手動の基準線を壊さないため。
    /// </summary>
    public static partial class ScriptCompilationTools
    {
        const string ApplyKeyPrefix = "AjisaiFlow.UnityAgent.ApplyScriptChanges.Run.";
        const string ApplyIndexKey = "AjisaiFlow.UnityAgent.ApplyScriptChanges.Ids";

        const int DefaultApplyWaitSeconds = 45;
        const int MaxApplySettleSeconds = 30;
        const int MaxApplyErrors = 200;

        /// <summary>SessionState に残す実行の数。古いものから消す。</summary>
        const int MaxRetainedRuns = 8;

        // 時間の決まり (終える条件・リロードの停止を解く条件) は ScriptChangeVerdict にある。
        // Unity に依存しないので、回帰テストのハーネスが境界を確かめている。
        const double AbandonAfterSeconds = ScriptChangeVerdict.AbandonAfterSeconds;

        /// <summary>判定の材料 (DLL を開いて MVID を読む) を集め直す最短間隔。</summary>
        const double ApplyEvalIntervalSeconds = 0.25;

        const string AmbiguousMvid = "ambiguous";

        [Serializable]
        sealed class ApplyRun
        {
            public string Id;
            public string State = "active";   // "active" / "final"
            public string AssemblyFilter = "";
            public int SettleSeconds;
            public int MaxErrors;
            // DateTime.UtcNow.Ticks: ドメインを跨いでも比べられる
            public long StartedTicks, RefreshEndTicks, CompileStartTicks, LastCompileStartTicks, CompileEndTicks,
                        ReloadStartTicks, ReloadEndTicks, FinishedTicks;
            public int ConsoleStartCount = -1;
            // 開始時に Debug.Log する行。あとでこの行を探して、そこから後を今回の出力として数える。
            public string ConsoleMarker = "";
            public bool CompileStarted, CompileFailed, FailedBeforeRun;
            // 呼び出しの時点で Unity が既にコンパイル / 取り込みをしていて、Refresh を呼ばずにそれを追った。
            public bool Adopted;
            public int CompilePasses, CompilerErrorCount, CompilerWarningCount, ReloadCount;
            public string AutoRefresh = "", Verdict = "", FinalText = "", ErrorText = "";
            public List<ApplyAsm> Assemblies = new List<ApplyAsm>();
            public List<ApplyMsg> Errors = new List<ApplyMsg>();

            public bool IsFinal => State == "final";
        }

        [Serializable]
        sealed class ApplyAsm
        {
            public string Name, Path;
            public long BaseTicks;
            public string BaseLoadedMvid, BaseDiskMvid;   // "" = 読み込まれていない / 読めない
        }

        [Serializable]
        sealed class ApplyMsg
        {
            public string File;
            public int Line, Column;
            public string Message;
        }

        /// <summary>判定時点の 1 アセンブリ。表示用の付帯情報を持つ。</summary>
        sealed class ApplyObserved
        {
            public ScriptChangeVerdict.AssemblyState S;
            public bool Ambiguous;
            public string DiskError;
        }

        // ── このドメインの追跡状態 (リロードで消えるので、正は SessionState) ──
        static ApplyRun _applyActive;
        static int _applyTick;
        static bool _applyPassHadErrors;
        static long _applyNextEvalTicks;
        static long _applyIdleSinceTicks;   // エディタが idle になった時刻 (0 = busy)

        // 待っている呼び出し (コルーチン) の数。コルーチンは捨てられることがあるので期限でも見る。
        static int _applyLiveWaiters;
        static long _applyLiveDeadlineTicks;
        static long _applyLiveDoneTicks;
        static int _applyLiveDoneTick;

        static bool _applyReloadLocked;
        static string _applyReloadLockRunId;
        static long _applyReloadLockedAtTicks;
        // LockReloadAssemblies を返していないことを、ドメインをまたいで覚えておく印。
        const string ApplyReloadLockHeldKey = "AjisaiFlow.UnityAgent.ApplyScriptChanges.ReloadLockHeld";

        [AgentTool(@"Apply edited scripts in one call: import them, wait for the compile and the domain reload, and return
ONE verdict on whether the new code is what the editor is running now. It replaces the chain
RecordAssemblyBaseline -> RefreshAssetDatabase -> WaitForCompilation -> CompareAssemblyBaseline ->
GetConsoleLogs -> VerifyLoadedVersion.

What it does: records the console position, each DLL's write time, the MVID of each loaded assembly
and the MVID of each DLL on disk (read from the file without loading it); calls AssetDatabase.Refresh();
then follows the compile and the reload, and compares loaded MVIDs against the on-disk DLL's MVID.

assemblyNames: comma-separated simple names to check (same format as RecordAssemblyBaseline). Leave
  empty to check every DLL in Library/ScriptAssemblies; the report then lists only what changed.
settleSeconds (default 3, max 30): if no compile starts, how long after the refresh to keep watching
  before concluding NOT_IMPORTED. Ignored when resuming.
waitSeconds (default 45): how long this call waits. settleSeconds + waitSeconds is capped at 50 s,
  because MCP clients drop a call at about 60 s; a cut is reported on a 'note:' line.
maxErrors (default 20, 1..200): compile errors to list (the count is always complete).
resumeId: a run id, its MCP callId, or 'last' (the newest run). With a resumeId nothing new is
  started and the other arguments except waitSeconds are ignored. A finished run's result can be read
  again any number of times in this editor session.

A SUCCESSFUL COMPILE RELOADS THE DOMAIN, which ends any call that is still running. The first call
usually comes back as '-32003 Unity reloaded the app domain while this call was running' (sometimes
as verdict RUNNING with a resumeId). Either way the run kept going and is tracked across the reload:
use the returned resumeId or interrupted callId as resumeId to read that specific run once Unity is idle.
If the client timed out, GetToolCallResult() lists recent calls and their resumeIds. Use 'last' only
if you know the newest run is yours. Never start another import just to retrieve a verdict.

The 'verdict:' line is one of:
  LOADED         — compiled and reloaded; the loaded MVIDs match the DLLs on disk. The new code runs.
                   (If nothing changed, the compile produced identical output, e.g. a comment edit.)
  COMPILE_FAILED — the compile failed; the old DLLs are still loaded. The errors are listed.
  NOT_IMPORTED   — Unity imported and compiled nothing. Reports Auto Refresh; Unity watches only
                   Assets/ and the packages under Packages/.
  STALE_LOADED   — a DLL on disk differs from the module loaded in the editor (reload not done, or the
                   DLL was replaced from outside).
  RUNNING        — not finished yet; call again with the resumeId shown.
  ERROR          — refused or failed (the text starts with 'Error:').
The result also gives the elapsed time split into import / compile / reload, each checked assembly's
MVID old -> new with the on-disk MVID, and the console errors and warnings logged since the start.

If Unity is already compiling or importing when this is called (e.g. Auto Refresh picked up the edit),
the run adopts that work instead of refreshing again: the baseline is still the code loaded now, and the
result says 'adopted'. Refuses in Play mode (importing a changed script there recompiles and ends the
session) and while another run is still in progress. VerifyLoadedVersion remains the tool for checking
a package's source path and imported assets.", Risk = ToolRisk.Caution, RiskExplicit = true)]
        public static IEnumerator ApplyScriptChanges(string assemblyNames = "", int settleSeconds = 3, int waitSeconds = DefaultApplyWaitSeconds,
                                                     int maxErrors = 20, string resumeId = "")
        {
            var notes = new StringBuilder();
            bool resuming = !string.IsNullOrWhiteSpace(resumeId);

            if (settleSeconds < 0) settleSeconds = 0;
            if (settleSeconds > MaxApplySettleSeconds)
            {
                notes.AppendLine($"note: settleSeconds={settleSeconds} was capped at {MaxApplySettleSeconds} s (the maximum).");
                settleSeconds = MaxApplySettleSeconds;
            }
            int settleBudget = resuming ? 0 : settleSeconds;
            if (waitSeconds <= 0) waitSeconds = DefaultApplyWaitSeconds;
            waitSeconds = Math.Max(1, EditorStateTools.ClampClientWait(waitSeconds, "waitSeconds",
                "settleSeconds + waitSeconds must fit in 50 s; while the verdict is RUNNING, call ApplyScriptChanges(resumeId:...) again to keep waiting.",
                out string waitNote, EditorStateTools.MaxClientWaitSeconds - settleBudget));
            if (waitNote != null) notes.AppendLine(waitNote);
            if (maxErrors < 1) maxErrors = 1;
            if (maxErrors > MaxApplyErrors)
            {
                notes.AppendLine($"note: maxErrors={maxErrors} was capped at {MaxApplyErrors}.");
                maxErrors = MaxApplyErrors;
            }

            long deadline = ApplyNow() + (long)((settleBudget + waitSeconds) * TimeSpan.TicksPerSecond);
            ApplyRun run;

            if (resuming)
            {
                string id = resumeId.Trim();
                run = string.Equals(id, "last", StringComparison.OrdinalIgnoreCase)
                    ? LoadNewestApplyRun() : LoadApplyRun(ToolCallLedger.ResolveReceiptId(nameof(ApplyScriptChanges), id));
                if (run == null)
                {
                    yield return ApplyWithNotes(notes, $"Error: unknown resumeId '{id}'. {DescribeKnownApplyRuns()} Runs are kept in SessionState: they survive domain reloads but not an editor restart, and only the newest {MaxRetainedRuns} are kept.\nverdict: {ScriptChangeVerdict.Error}");
                    yield break;
                }
                ToolCallLedger.TrackReceipt(Invoker.CurrentCall, nameof(ApplyScriptChanges), run.Id);
                if (run.IsFinal)
                {
                    yield return ApplyWithNotes(notes, run.FinalText);
                    yield break;
                }
                // 同じ実行の、このドメインでの実体を使う (イベントが書き込むのはそちら)。
                if (_applyActive != null && _applyActive.Id == run.Id)
                {
                    run = _applyActive;
                }
                else if (_applyActive != null && !_applyActive.IsFinal)
                {
                    // 追跡できるのは 1 本だけ。別の実行が進んでいるなら、この実行はもう進まない。
                    FinalizeApplyError(run, $"run {run.Id} is no longer tracked: run {_applyActive.Id} replaced it. Call ApplyScriptChanges(resumeId:'{_applyActive.Id}') instead.");
                    yield return ApplyWithNotes(notes, run.FinalText);
                    yield break;
                }
                else
                {
                    _applyActive = run;
                }
            }
            else
            {
                if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    yield return ApplyWithNotes(notes, "Error: Refusing to apply script changes in Play mode. Importing a changed script during Play recompiles and ends the play session. Exit Play mode first (SetPlayMode), then call ApplyScriptChanges again.\nverdict: " + ScriptChangeVerdict.Error);
                    yield break;
                }
                var previous = _applyActive;
                if (previous != null && !previous.IsFinal)
                {
                    double age = ApplySecs(previous.StartedTicks, ApplyNow());
                    if (age < AbandonAfterSeconds)
                    {
                        yield return ApplyWithNotes(notes, $"Error: run {previous.Id} is still in progress (started {Secs(age)}s ago). Call ApplyScriptChanges(resumeId:'{previous.Id}') to get its verdict before starting another.\nverdict: {ScriptChangeVerdict.Error}");
                        yield break;
                    }
                    FinalizeApplyError(previous, $"run abandoned: it was still unfinished {Secs(age)}s after it started, and a new run replaced it.");
                }

                var names = ResolveNames(assemblyNames);
                if (names.Count == 0)
                {
                    string why = string.IsNullOrWhiteSpace(assemblyNames)
                        ? $"Error: nothing to check — no DLL found in {ScriptAssembliesDir}. The project may never have compiled, or the path is unreadable."
                        : $"Error: nothing to check — '{assemblyNames}' resolved to no assembly name.";
                    yield return ApplyWithNotes(notes, why + "\nverdict: " + ScriptChangeVerdict.Error);
                    yield break;
                }

                run = StartApplyRun(names, assemblyNames, settleSeconds, maxErrors);
                // Associate the run before Refresh, which can itself trigger a domain reload.
                ToolCallLedger.TrackReceipt(Invoker.CurrentCall, nameof(ApplyScriptChanges), run.Id);
            }

            BeginApplyLiveWait(deadline);
            try
            {
                if (!resuming && run.Adopted)
                {
                    // 既に走っている取り込み / コンパイルを追う。Refresh は呼ばない (取り込み中には呼べない)。
                    run.RefreshEndTicks = ApplyNow();
                    SaveApplyRun(run);
                }
                else if (!resuming)
                {
                    string refreshError = TryRefreshNow();
                    run.RefreshEndTicks = ApplyNow();
                    SaveApplyRun(run);
                    if (refreshError != null)
                    {
                        FinalizeApplyError(run, $"AssetDatabase.Refresh() threw — {refreshError}. Nothing was imported. This usually means the editor is in a state that forbids importing (an import already running, or a modal dialog); check GetEditorState.");
                        yield return ApplyWithNotes(notes, run.FinalText);
                        yield break;
                    }
                }
                else
                {
                    LockIfReloadPendingWithoutLock(run);
                }

                string result = null;
                while (result == null)
                {
                    result = PollApplyRun(run, deadline);
                    if (result == null) yield return null;
                }
                if (Invoker.CurrentCall != null) Invoker.CurrentCall.FollowPending = !run.IsFinal;
                yield return ApplyWithNotes(notes, result);
            }
            finally
            {
                // 最後の yield の次の MoveNext (結果がクライアントへ渡る直前) にここへ来る。
                // ガードはこれを見てからリロードの停止を解く。
                EndApplyLiveWait();
            }
        }

        // ─────────────────────────────────────────────────────────────
        // 実行の開始・待機
        // ─────────────────────────────────────────────────────────────

        static ApplyRun StartApplyRun(List<string> names, string filter, int settleSeconds, int maxErrors)
        {
            var run = new ApplyRun
            {
                Id = "apply-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                AssemblyFilter = filter ?? "",
                SettleSeconds = settleSeconds,
                MaxErrors = maxErrors,
                StartedTicks = ApplyNow(),
                FailedBeforeRun = SafeScriptCompilationFailed(),
                AutoRefresh = EditorStateTools.SampleAutoRefresh(),
                ConsoleStartCount = ConsoleTools.GetEntryCount(),
            };

            // 既に走っているコンパイルを引き取る。compilationStarted はもう過ぎているので、ここでパスを開く。
            // 読み込み済みの MVID はリロードまで古いままなので、下の基準はそのまま「今動いているコード」を指す。
            bool compiling = EditorApplication.isCompiling;
            if (compiling || EditorApplication.isUpdating)
            {
                run.Adopted = true;
                if (compiling)
                {
                    run.CompileStarted = true;
                    run.CompileStartTicks = run.StartedTicks;
                    run.LastCompileStartTicks = run.StartedTicks;
                    run.CompilePasses = 1;
                }
            }

            var loaded = LoadedMvids();
            foreach (string name in names)
            {
                string path = ResolveAssemblyPath(name);
                long ticks = FileTicks(path);
                run.Assemblies.Add(new ApplyAsm
                {
                    Name = name,
                    Path = path,
                    BaseTicks = ticks,
                    BaseLoadedMvid = LoadedMvidOf(loaded, name, out _) ?? "",
                    BaseDiskMvid = ticks == 0 ? "" : DiskMvid(path, out _) ?? "",
                });
            }

            RegisterApplyRun(run);
            _applyActive = run;
            _applyNextEvalTicks = 0;

            // Clear on Recompile などで消されても分かるよう、開始の印を残す。消えた印は「消された」の合図。
            run.ConsoleMarker = $"[UnityAgent] ApplyScriptChanges {run.Id} started";
            Debug.Log(run.ConsoleMarker);
            SaveApplyRun(run);
            return run;
        }

        /// <summary>1 tick 分の判定。結果の文字列か、まだ待つなら null。</summary>
        static string PollApplyRun(ApplyRun run, long deadline)
        {
            if (TryFinalizeApply(run)) return run.FinalText;
            if (_applyReloadLocked && _applyReloadLockRunId == run.Id)
                return ApplyRunningText(run, "domain reload pending");
            if (ApplyNow() >= deadline) return ApplyRunningText(run, null);
            return null;
        }

        /// <summary>
        /// 続きを取りに来た時点で、コンパイルは成功したのにリロードがまだ (待っている呼び出しが
        /// 無いあいだに終わったコンパイル) なら、この呼び出しはリロードで切れる。ディスクと読み込み済みが
        /// 食い違っている (= リロードが来る) ときだけリロードを止め、すぐ RUNNING を返す。
        /// 食い違いが無ければ出力が同じでリロードは来ないので、止めずに判定を待つ。
        /// </summary>
        static void LockIfReloadPendingWithoutLock(ApplyRun run)
        {
            if (_applyReloadLocked || !ApplyReloadPending(run)) return;
            if (!AnyScriptAssemblyStale()) return;
            AcquireApplyReloadLock(run);
        }

        static ScriptChangeVerdict.RunClock ApplyClock(ApplyRun run) => new ScriptChangeVerdict.RunClock
        {
            Started = run.StartedTicks,
            RefreshEnd = run.RefreshEndTicks,
            LastCompileStart = run.LastCompileStartTicks,
            CompileEnd = run.CompileEndTicks,
            ReloadStart = run.ReloadStartTicks,
            ReloadEnd = run.ReloadEndTicks,
            CompileStarted = run.CompileStarted,
            CompileFailed = run.CompileFailed,
            Adopted = run.Adopted,
            SettleSeconds = run.SettleSeconds,
        };

        static bool ApplyCompilePassOpen(ApplyRun run) => ScriptChangeVerdict.CompilePassOpen(ApplyClock(run));

        static bool ApplyReloadPending(ApplyRun run) => ScriptChangeVerdict.ReloadPending(ApplyClock(run));

        static void BeginApplyLiveWait(long deadline)
        {
            _applyLiveWaiters++;
            if (deadline > _applyLiveDeadlineTicks) _applyLiveDeadlineTicks = deadline;
        }

        static void EndApplyLiveWait()
        {
            if (_applyLiveWaiters > 0) _applyLiveWaiters--;
            if (_applyLiveWaiters == 0)
            {
                _applyLiveDoneTicks = ApplyNow();
                _applyLiveDoneTick = _applyTick;
            }
        }

        /// <summary>結果を待っている呼び出しがあるか。捨てられたコルーチンは期限 + 2 s で数えなくなる。</summary>
        static bool ApplyLiveCallWaiting()
            => ScriptChangeVerdict.LiveCallWaiting(_applyLiveWaiters, _applyLiveDeadlineTicks, ApplyNow());

        // ─────────────────────────────────────────────────────────────
        // 追跡 (ドメインごとに掛け直す)
        // ─────────────────────────────────────────────────────────────

        [InitializeOnLoadMethod]
        static void InitApplyTracker()
        {
            // LockReloadAssemblies の回数は Unity 側にあり、ドメインが入れ替わっても残る。前のドメインが
            // 止めたまま入れ替わったなら、ここで解かないと、以後このエディタは二度とリロードしない。
            if (SessionState.GetBool(ApplyReloadLockHeldKey, false))
            {
                SessionState.EraseBool(ApplyReloadLockHeldKey);
                try
                {
                    EditorApplication.UnlockReloadAssemblies();
                    AgentLogger.Warning(LogTag.Tool, "ApplyScriptChanges released a domain-reload hold left by the previous domain.");
                }
                catch (Exception ex)
                {
                    AgentLogger.Warning(LogTag.Tool, $"ApplyScriptChanges could not release the previous domain's reload hold: {ex.GetType().Name}: {ex.Message}");
                }
            }

            _applyActive = null;
            var newest = LoadNewestApplyRun();
            if (newest != null && !newest.IsFinal)
            {
                _applyActive = newest;
                // beforeAssemblyReload で控えた開始に対応する終わり。このメソッドはリロード後のドメインで走る。
                bool dirty = false;
                if (newest.ReloadStartTicks > newest.ReloadEndTicks)
                {
                    newest.ReloadEndTicks = ApplyNow();
                    newest.ReloadCount++;
                    dirty = true;
                }
                // ドメインが入れ替わったのなら、前のドメインの Refresh() は確実に終わっている。
                // 終わりを書く前に入れ替わった実行は、ここで書かないと 900 s まで「取り込み中」のままになる。
                if (newest.RefreshEndTicks == 0)
                {
                    newest.RefreshEndTicks = newest.ReloadStartTicks > 0 ? newest.ReloadStartTicks : ApplyNow();
                    dirty = true;
                }
                if (dirty) SaveApplyRun(newest);
            }

            CompilationPipeline.compilationStarted += OnApplyCompilationStarted;
            CompilationPipeline.assemblyCompilationFinished += OnApplyAssemblyCompiled;
            CompilationPipeline.compilationFinished += OnApplyCompilationFinished;
            AssemblyReloadEvents.beforeAssemblyReload += OnApplyBeforeReload;
            EditorApplication.update += TickApplyTracker;
        }

        static void OnApplyCompilationStarted(object _)
        {
            _applyPassHadErrors = false;
            var run = _applyActive;
            if (run == null || run.IsFinal) return;
            long now = ApplyNow();
            run.CompileStarted = true;
            if (run.CompileStartTicks == 0) run.CompileStartTicks = now;
            run.LastCompileStartTicks = now;
            run.CompilePasses++;
            // 判定は最後のパスについて行う。前のパスのエラーは持ち越さない。
            run.CompileFailed = false;
            run.CompilerErrorCount = 0;
            run.CompilerWarningCount = 0;
            run.Errors.Clear();
            SaveApplyRun(run);
        }

        static void OnApplyAssemblyCompiled(string path, CompilerMessage[] messages)
        {
            if (messages == null) return;
            // パスの失敗の旗は、実行が無くても立てる。パスの途中で始まった実行 (引き取り) が、
            // 始まる前に終わったアセンブリの失敗も知るため。
            foreach (var m in messages)
                if (m.type == CompilerMessageType.Error) _applyPassHadErrors = true;

            var run = _applyActive;
            if (run == null || run.IsFinal) return;
            bool touched = false;
            foreach (var m in messages)
            {
                if (m.type == CompilerMessageType.Error)
                {
                    _applyPassHadErrors = true;
                    run.CompilerErrorCount++;
                    touched = true;
                    if (run.Errors.Count < Math.Max(1, run.MaxErrors))
                        run.Errors.Add(new ApplyMsg { File = m.file ?? "", Line = m.line, Column = m.column, Message = m.message ?? "" });
                }
                else if (m.type == CompilerMessageType.Warning)
                {
                    run.CompilerWarningCount++;
                    touched = true;
                }
            }
            if (touched) SaveApplyRun(run);
        }

        static void OnApplyCompilationFinished(object _)
        {
            var run = _applyActive;
            if (run == null || run.IsFinal) return;
            run.CompileEndTicks = ApplyNow();
            run.CompileFailed = _applyPassHadErrors || run.CompilerErrorCount > 0;
            SaveApplyRun(run);

            // 成功したコンパイルの直後にリロードが来る。結果を待っている呼び出しがあれば、
            // RUNNING を返し終えるまでリロードを止める。止めるのは長くて ReloadLockMaxSeconds。
            if (!run.CompileFailed && ApplyLiveCallWaiting() && !_applyReloadLocked)
                AcquireApplyReloadLock(run);
        }

        static void OnApplyBeforeReload()
        {
            // リロードが始まるなら、止めていた分を必ず返す。返さずに入れ替わると、Unity 側の回数だけが残る。
            if (_applyReloadLocked) ReleaseApplyReloadLock();

            var run = _applyActive;
            if (run == null || run.IsFinal) return;
            run.ReloadStartTicks = ApplyNow();
            if (run.RefreshEndTicks == 0) run.RefreshEndTicks = run.ReloadStartTicks;   // Refresh() の中でのリロード
            SaveApplyRun(run);
        }

        static void TickApplyTracker()
        {
            unchecked { _applyTick++; }
            if (_applyReloadLocked) GuardApplyReloadLock();

            var run = _applyActive;
            if (run == null) return;
            if (run.IsFinal)
            {
                _applyActive = null;
                return;
            }
            TryFinalizeApply(run);
        }

        static void AcquireApplyReloadLock(ApplyRun run)
        {
            try
            {
                EditorApplication.LockReloadAssemblies();
                _applyReloadLocked = true;
                _applyReloadLockRunId = run.Id;
                _applyReloadLockedAtTicks = ApplyNow();
                SessionState.SetBool(ApplyReloadLockHeldKey, true);
            }
            catch (Exception ex)
            {
                AgentLogger.Warning(LogTag.Tool, $"ApplyScriptChanges could not hold the domain reload: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// リロードの停止は必ず解く。待っていた呼び出しが結果を渡し終えて 2 tick と 0.2 s 経ったか、
        /// 止めてから ReloadLockMaxSeconds 経ったか、早いほう。1 回だけ解く。
        /// </summary>
        static void GuardApplyReloadLock()
        {
            if (ScriptChangeVerdict.ShouldReleaseReloadLock(ApplyNow(), _applyReloadLockedAtTicks, _applyLiveWaiters,
                    _applyLiveDeadlineTicks, _applyLiveDoneTicks, _applyLiveDoneTick, _applyTick))
                ReleaseApplyReloadLock();
        }

        static void ReleaseApplyReloadLock()
        {
            if (!_applyReloadLocked) return;
            _applyReloadLocked = false;
            _applyReloadLockRunId = null;
            SessionState.EraseBool(ApplyReloadLockHeldKey);
            try
            {
                EditorApplication.UnlockReloadAssemblies();
            }
            catch (Exception ex)
            {
                AgentLogger.Warning(LogTag.Tool, $"ApplyScriptChanges could not release the domain reload: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ─────────────────────────────────────────────────────────────
        // 判定
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 終わっていれば判定を書いて true。エディタが idle で、次のどれかに当てはまるときに終える:
        /// コンパイル失敗 / 最後のコンパイルの後にリロードが済んだ / コンパイル成功からリロードが来ないまま
        /// NoReloadGraceSeconds / コンパイルが始まらないまま settle 経過 / 古すぎる (ERROR)。
        /// </summary>
        static bool TryFinalizeApply(ApplyRun run)
        {
            if (run.IsFinal) return true;
            long now = ApplyNow();
            var clock = ApplyClock(run);
            if (ScriptChangeVerdict.ShouldAbandon(clock, now))
            {
                FinalizeApplyError(run, $"gave up waiting after {Secs(ApplySecs(run.StartedTicks, now))}s: the editor never settled (isCompiling: {EditorApplication.isCompiling}, isUpdating: {EditorApplication.isUpdating}). Check GetEditorState for a modal dialog, then call ApplyScriptChanges again.");
                return true;
            }

            bool busy = EditorApplication.isCompiling || EditorApplication.isUpdating;
            if (busy) _applyIdleSinceTicks = 0;
            else if (_applyIdleSinceTicks == 0) _applyIdleSinceTicks = now;

            if (run.Adopted && busy && !run.CompileStarted && run.RefreshEndTicks != 0)
            {
                // 引き取った取り込みが続いている間は settle を数え始めない (取り込みの終わりを Refresh の終わりと見る)。
                run.RefreshEndTicks = now;
                return false;
            }
            if (ScriptChangeVerdict.AdoptedPassStuck(clock, _applyIdleSinceTicks, now))
            {
                // 引き取ったパスの compilationFinished は実行の前に来ていた。結果はエディタの旗で補う。
                run.CompileEndTicks = now;
                run.CompileFailed = _applyPassHadErrors || SafeScriptCompilationFailed();
                SaveApplyRun(run);
                clock = ApplyClock(run);
            }

            if (ScriptChangeVerdict.Blocked(clock, busy, _applyReloadLocked && _applyReloadLockRunId == run.Id)) return false;
            if (now < _applyNextEvalTicks) return false;
            _applyNextEvalTicks = now + (long)(ApplyEvalIntervalSeconds * TimeSpan.TicksPerSecond);

            switch (ScriptChangeVerdict.NextStep(clock, now, out double since, out double grace))
            {
                case ScriptChangeVerdict.ApplyStep.Wait:
                    return false;
                case ScriptChangeVerdict.ApplyStep.Finalize:
                    FinalizeApply(run, CollectApplyStates(run));
                    return true;
                default:
                    var states = CollectApplyStates(run);
                    if (ScriptChangeVerdict.KeepWaitingForStaleReload(since, grace) && AnyApplyStale(states)) return false;
                    FinalizeApply(run, states);
                    return true;
            }
        }

        static bool AnyApplyStale(List<ApplyObserved> states)
        {
            foreach (var s in states)
                if (ScriptChangeVerdict.IsStale(s.S)) return true;
            return false;
        }

        static List<ApplyObserved> CollectApplyStates(ApplyRun run)
        {
            var loaded = LoadedMvids();
            var list = new List<ApplyObserved>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in run.Assemblies)
            {
                seen.Add(a.Name);
                string path = string.IsNullOrEmpty(a.Path) ? ResolveAssemblyPath(a.Name) : a.Path;
                list.Add(ReadApplyNow(a.Name, path, a.BaseTicks, NullIfEmpty(a.BaseLoadedMvid), NullIfEmpty(a.BaseDiskMvid), loaded));
            }

            // 全 DLL を見ているときは、実行中に新しく建ったアセンブリも拾う。
            if (string.IsNullOrWhiteSpace(run.AssemblyFilter))
            {
                var names = new List<string>(SnapshotScriptAssemblies().Keys);
                names.Sort(StringComparer.OrdinalIgnoreCase);
                foreach (string name in names)
                {
                    if (seen.Contains(name)) continue;
                    list.Add(ReadApplyNow(name, System.IO.Path.Combine(ScriptAssembliesDir, name + ".dll"), 0, null, null, loaded));
                }
            }
            return list;
        }

        static ApplyObserved ReadApplyNow(string name, string path, long baseTicks, string baseLoaded, string baseDisk,
                                     Dictionary<string, string> loaded)
        {
            long ticks = FileTicks(path);
            string diskError = null;
            string disk = ticks == 0 ? null : DiskMvid(path, out diskError);
            string nowLoaded = LoadedMvidOf(loaded, name, out bool ambiguous);
            return new ApplyObserved
            {
                S = new ScriptChangeVerdict.AssemblyState
                {
                    Name = name,
                    BaseTicks = baseTicks,
                    NowTicks = ticks,
                    BaseLoadedMvid = baseLoaded,
                    NowLoadedMvid = nowLoaded,
                    BaseDiskMvid = baseDisk,
                    NowDiskMvid = disk,
                },
                Ambiguous = ambiguous,
                DiskError = diskError,
            };
        }

        static void FinalizeApply(ApplyRun run, List<ApplyObserved> states)
        {
            var plain = new List<ScriptChangeVerdict.AssemblyState>(states.Count);
            foreach (var s in states) plain.Add(s.S);

            // 主の信号はコンパイラのメッセージ。scriptCompilationFailed は補助で、呼び出し前から
            // 失敗していたプロジェクトでは使わない (前からのエラーを今回の失敗と読まないため)。
            bool failed = run.CompileFailed
                          || (run.CompileStarted && run.CompilerErrorCount == 0 && !run.FailedBeforeRun && SafeScriptCompilationFailed());
            run.Verdict = ScriptChangeVerdict.Classify(run.CompileStarted, failed, run.CompilerErrorCount, plain);
            run.FinishedTicks = ApplyNow();
            run.FinalText = FormatApplyResult(run, states, failed);
            run.State = "final";
            SaveApplyRun(run);
            if (_applyActive == run || (_applyActive != null && _applyActive.Id == run.Id)) _applyActive = null;
        }

        static void FinalizeApplyError(ApplyRun run, string message)
        {
            run.Verdict = ScriptChangeVerdict.Error;
            run.ErrorText = message;
            run.FinishedTicks = ApplyNow();
            var sb = new StringBuilder();
            sb.AppendLine("Error: " + message);
            sb.AppendLine("verdict: " + ScriptChangeVerdict.Error);
            sb.AppendLine("resumeId: " + run.Id);
            sb.Append("elapsed: " + ApplyElapsedText(run, run.FinishedTicks));
            run.FinalText = sb.ToString();
            run.State = "final";
            SaveApplyRun(run);
            if (_applyActive == run || (_applyActive != null && _applyActive.Id == run.Id)) _applyActive = null;
        }

        // ─────────────────────────────────────────────────────────────
        // 出力
        // ─────────────────────────────────────────────────────────────

        static string FormatApplyResult(ApplyRun run, List<ApplyObserved> states, bool failed)
        {
            var sb = new StringBuilder();
            sb.AppendLine("verdict: " + run.Verdict);
            sb.AppendLine("resumeId: " + run.Id);
            sb.AppendLine("elapsed: " + ApplyElapsedText(run, run.FinishedTicks));
            sb.AppendLine("autoRefresh: " + (string.IsNullOrEmpty(run.AutoRefresh) ? EditorStateTools.SampleAutoRefresh() : run.AutoRefresh));
            if (run.Adopted) sb.AppendLine(ApplyAdoptedLine);

            int changed = 0;
            foreach (var s in states) if (ScriptChangeVerdict.IsChanged(s.S)) changed++;
            sb.AppendLine($"assemblies: {changed}/{states.Count} changed");

            bool explicitFilter = !string.IsNullOrWhiteSpace(run.AssemblyFilter);
            int listed = 0, unlisted = 0, unchanged = 0;
            foreach (var s in states)
            {
                bool isChanged = ScriptChangeVerdict.IsChanged(s.S);
                bool isStale = ScriptChangeVerdict.IsStale(s.S);
                if (!explicitFilter && !isChanged && !isStale)
                {
                    unchanged++;
                    continue;
                }
                if (listed >= MaxListedAssemblies)
                {
                    unlisted++;
                    continue;
                }
                listed++;
                AppendApplyAssembly(sb, s, isStale);
            }
            if (unlisted > 0) sb.AppendLine($"  ... and {unlisted} more");
            if (unchanged > 0) sb.AppendLine($"  unchanged: {unchanged}");

            sb.AppendLine($"compileErrors: {run.CompilerErrorCount}   compileWarnings: {run.CompilerWarningCount}"
                + (run.CompilePasses > 1 ? $"   (last of {run.CompilePasses} compile passes)" : ""));
            foreach (var e in run.Errors) sb.AppendLine("  " + FormatCompilerMessage(e));
            if (run.CompilerErrorCount > run.Errors.Count)
                sb.AppendLine($"  ... and {run.CompilerErrorCount - run.Errors.Count} more");
            if (failed && run.CompilerErrorCount == 0)
                sb.AppendLine("  (the editor reports that script compilation failed, but no compiler message reached this run; read GetConsoleLogs(severity:'error'))");

            AppendApplyConsole(sb, run);
            sb.Append(ApplyGuidance(run, states, changed));
            return sb.ToString().TrimEnd();
        }

        static void AppendApplyAssembly(StringBuilder sb, ApplyObserved s, bool isStale)
        {
            var a = s.S;
            string now = a.NowLoadedMvid ?? (s.Ambiguous ? "(loaded more than once)" : "(not loaded)");
            string before = a.BaseLoadedMvid ?? "(not loaded)";
            string disk = a.NowDiskMvid ?? (a.NowTicks == 0 ? "no file" : "unreadable" + (s.DiskError != null ? ": " + s.DiskError : ""));
            sb.AppendLine($"  assembly {a.Name}");
            sb.AppendLine($"    mvid: {before} -> {now}   (disk: {disk})" + (isStale ? "   STALE: loaded != disk" : ""));

            string status;
            if (a.BaseTicks == 0 && a.NowTicks != 0) status = "new";
            else if (a.BaseTicks != 0 && a.NowTicks == 0) status = "gone";
            else if (a.BaseTicks != a.NowTicks) status = "rebuilt";
            else status = "unchanged";
            sb.AppendLine($"    built: {Stamp(a.NowTicks)} ({status})");
        }

        static string FormatCompilerMessage(ApplyMsg e)
        {
            string message = (e.Message ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (message.Length > 400) message = message.Substring(0, 400) + "…";
            // Unity の CompilerMessage.message は多くの場合 "path(line,col): error CSxxxx: ..." を含む。
            if (!string.IsNullOrEmpty(e.File) && message.IndexOf(e.File, StringComparison.OrdinalIgnoreCase) >= 0)
                return message;
            return string.IsNullOrEmpty(e.File) ? message : $"{e.File}({e.Line},{e.Column}): {message}";
        }

        /// <summary>
        /// 今回の出力を数える。開始の印の行より後ろが今回の分。前後の件数の比較では、Clear on Recompile で
        /// 消えたあと開始時より多く出力されると消去に気づけず、今回の先頭を飛ばしてしまう (印ならそれが無い)。
        /// </summary>
        static void AppendApplyConsole(StringBuilder sb, ApplyRun run)
        {
            int marker = string.IsNullOrEmpty(run.ConsoleMarker) ? -1 : ConsoleTools.FindLastEntryContaining(run.ConsoleMarker);
            int since;
            string note = null;
            if (marker >= 0)
            {
                since = marker;
            }
            else
            {
                if (run.ConsoleStartCount < 0 || ConsoleTools.GetEntryCount() < 0)
                {
                    sb.AppendLine("newConsoleErrors: unknown   (the console could not be read; call GetConsoleLogs(severity:'error'))");
                    return;
                }
                // 印が無い: 消された (Clear on Recompile など) か、Console ウィンドウで info を隠している。
                // どちらか決められないので、取りこぼさない側 (今ある全件) で数える。
                since = -1;
                note = "  note: the start marker line is gone: the console was cleared during the run (for example Clear on Recompile), or info messages are hidden in the Console window. These counts cover every entry now in the console.";
            }
            if (!ConsoleTools.TryCountBySeverity(null, null, since, out var counts, out string err))
            {
                sb.AppendLine($"newConsoleErrors: unknown ({err})");
                return;
            }
            sb.AppendLine($"newConsoleErrors: {counts.errors}   newConsoleWarnings: {counts.warnings}   (GetConsoleLogs(severity:'error', sinceIndex:{since}))");
            if (note != null) sb.AppendLine(note);
        }

        static string ApplyGuidance(ApplyRun run, List<ApplyObserved> states, int changed)
        {
            switch (run.Verdict)
            {
                case ScriptChangeVerdict.Loaded:
                    if (changed == 0 && !string.IsNullOrWhiteSpace(run.AssemblyFilter))
                        return "A compile ran, but none of the requested assemblies changed: either their output was identical (e.g. a comment-only edit), or the edited file belongs to another assembly. Leave assemblyNames empty to check every DLL.";
                    if (changed == 0)
                        return "The compile ran and produced identical output (e.g. a comment-only edit), so there was nothing new to load. The editor is running the current code.";
                    return run.ReloadCount > 0
                        ? "The new build is loaded: the domain reloaded and the loaded MVIDs match the DLLs on disk."
                        : "The DLLs changed and the loaded modules match them.";
                case ScriptChangeVerdict.CompileFailed:
                    return "The compile failed, so the old DLLs are still loaded and the editor is running the previous code. Fix the errors above, then call ApplyScriptChanges again.";
                case ScriptChangeVerdict.NotImported:
                {
                    var sb = new StringBuilder();
                    sb.Append("Unity imported nothing and compiled nothing.");
                    if ((run.AutoRefresh ?? "").StartsWith("DISABLED", StringComparison.Ordinal))
                        sb.Append(" Auto Refresh is OFF (this call refreshed explicitly anyway).");
                    sb.Append(" Either the edits were already compiled before this call, or nothing changed under Assets/ or a package under Packages/ — Unity watches only those, so files anywhere else are invisible to it. Check that the file was saved to the path you meant.");
                    if (run.FailedBeforeRun)
                        sb.Append(" The project already had compile errors before this call (the editor reported script compilation as failed); read them with GetConsoleLogs(severity:'error').");
                    return sb.ToString();
                }
                case ScriptChangeVerdict.StaleLoaded:
                    return "A DLL on disk differs from the module loaded in the editor (marked STALE above): the domain has not reloaded with the new build, or the DLL was replaced from outside. Call TriggerDomainReload(confirm:true) to load it; for a DLL inside Assets/, reimport it with ImportAssetOptions.ForceUpdate first. Then call ApplyScriptChanges again to confirm.";
                default:
                    return "";
            }
        }

        static string ApplyRunningText(ApplyRun run, string phase)
        {
            long now = ApplyNow();
            if (phase == null)
            {
                if (ApplyCompilePassOpen(run) || EditorApplication.isCompiling) phase = "compiling";
                else if (ApplyReloadPending(run)) phase = "domain reload pending";
                else if (run.RefreshEndTicks == 0 || EditorApplication.isUpdating) phase = "importing";
                else phase = "waiting for the editor to settle";
            }
            var sb = new StringBuilder();
            sb.AppendLine("verdict: " + ScriptChangeVerdict.Running);
            sb.AppendLine("resumeId: " + run.Id);
            sb.AppendLine("phase: " + phase);
            sb.AppendLine("elapsed: " + ApplyElapsedText(run, now) + " so far");
            if (run.Adopted) sb.AppendLine(ApplyAdoptedLine);
            if (run.CompilerErrorCount > 0) sb.AppendLine($"compileErrors so far: {run.CompilerErrorCount}");
            sb.Append($"Call ApplyScriptChanges(resumeId:'{run.Id}') to check this run. "
                + "If Unity reloads, use the same resumeId after reconnecting. This does not start another import.");
            return sb.ToString();
        }

        const string ApplyAdoptedLine = "adopted: a compile/import was already running when this call started; no Refresh was issued.";

        static string ApplyElapsedText(ApplyRun run, long endTicks)
        {
            double total = ApplySecs(run.StartedTicks, endTicks);
            long importEnd = run.CompileStartTicks > 0 ? run.CompileStartTicks : run.RefreshEndTicks;
            string import = ApplyPhase(run.StartedTicks, importEnd);
            string compile = ApplyPhase(run.CompileStartTicks, run.CompileEndTicks);
            string reload = run.ReloadEndTicks > 0
                ? ApplyPhase(run.CompileEndTicks > 0 && run.CompileEndTicks <= run.ReloadEndTicks ? run.CompileEndTicks : run.ReloadStartTicks, run.ReloadEndTicks)
                : "-";
            string text = $"{Secs(total)}s (import {import} / compile {compile} / reload {reload})";
            if (run.ReloadCount > 1) text += $"   reloads: {run.ReloadCount}";
            return text;
        }

        static string ApplyPhase(long from, long to)
            => from > 0 && to >= from ? Secs(ApplySecs(from, to)) + "s" : "-";

        // ─────────────────────────────────────────────────────────────
        // MVID
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 読み込み済みアセンブリの「単純名 → MVID」。同じ単純名が複数読み込まれていれば
        /// どれを比べるべきか決められないので AmbiguousMvid にする。動的アセンブリは飛ばす。
        /// </summary>
        static Dictionary<string, string> LoadedMvids()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name, mvid;
                try
                {
                    if (asm.IsDynamic) continue;
                    name = asm.GetName().Name;
                    mvid = asm.ManifestModule.ModuleVersionId.ToString("D");
                }
                catch (Exception)
                {
                    continue;
                }
                if (string.IsNullOrEmpty(name)) continue;
                map[name] = map.ContainsKey(name) ? AmbiguousMvid : mvid;
            }
            return map;
        }

        static string LoadedMvidOf(Dictionary<string, string> loaded, string name, out bool ambiguous)
        {
            ambiguous = false;
            if (!loaded.TryGetValue(name, out string mvid)) return null;
            if (mvid == AmbiguousMvid)
            {
                ambiguous = true;
                return null;
            }
            return mvid;
        }

        static string DiskMvid(string path, out string error)
            => AssemblyMvidReader.TryReadMvid(path, out var mvid, out error) ? mvid.ToString("D") : null;

        /// <summary>Library/ScriptAssemblies のどれかで、ディスクの MVID と読み込み済みの MVID が違うか。</summary>
        static bool AnyScriptAssemblyStale()
        {
            var loaded = LoadedMvids();
            var dir = ScriptAssembliesDir;
            foreach (string name in SnapshotScriptAssemblies().Keys)
            {
                string now = LoadedMvidOf(loaded, name, out _);
                if (now == null) continue;
                string disk = DiskMvid(System.IO.Path.Combine(dir, name + ".dll"), out _);
                if (disk != null && !ScriptChangeVerdict.GuidEquals(disk, now)) return true;
            }
            return false;
        }

        // ─────────────────────────────────────────────────────────────
        // SessionState
        // ─────────────────────────────────────────────────────────────

        static void SaveApplyRun(ApplyRun run)
            => SessionState.SetString(ApplyKeyPrefix + run.Id, JsonUtility.ToJson(run));

        static List<string> ApplyRunIds()
        {
            var ids = new List<string>();
            foreach (string id in SessionState.GetString(ApplyIndexKey, "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                ids.Add(id.Trim());
            return ids;
        }

        static void RegisterApplyRun(ApplyRun run)
        {
            var ids = ApplyRunIds();
            ids.Remove(run.Id);
            ids.Add(run.Id);
            while (ids.Count > MaxRetainedRuns)
            {
                SessionState.EraseString(ApplyKeyPrefix + ids[0]);
                ids.RemoveAt(0);
            }
            SessionState.SetString(ApplyIndexKey, string.Join(",", ids));
            SaveApplyRun(run);
        }

        static ApplyRun LoadApplyRun(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            if (_applyActive != null && _applyActive.Id == id) return _applyActive;
            string json = SessionState.GetString(ApplyKeyPrefix + id, "");
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var run = JsonUtility.FromJson<ApplyRun>(json);
                if (run == null || run.Id != id) return null;
                if (run.Assemblies == null) run.Assemblies = new List<ApplyAsm>();
                if (run.Errors == null) run.Errors = new List<ApplyMsg>();
                return run;
            }
            catch (Exception)
            {
                return null;
            }
        }

        static ApplyRun LoadNewestApplyRun()
        {
            var ids = ApplyRunIds();
            for (int i = ids.Count - 1; i >= 0; i--)
            {
                var run = LoadApplyRun(ids[i]);
                if (run != null) return run;
            }
            return null;
        }

        static string DescribeKnownApplyRuns()
        {
            var ids = ApplyRunIds();
            if (ids.Count == 0) return "No run has been started in this editor session.";
            var parts = new List<string>();
            for (int i = ids.Count - 1; i >= 0; i--)
            {
                var run = LoadApplyRun(ids[i]);
                if (run == null) continue;
                parts.Add($"{run.Id} ({(run.IsFinal ? run.Verdict : "in progress")})");
            }
            return parts.Count == 0 ? "No run has been started in this editor session." : "Known runs, newest first: " + string.Join(", ", parts) + ".";
        }

        // ─────────────────────────────────────────────────────────────
        // small helpers
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 呼び出しごとの note: 行を結果に添える。"Error:" で始まる結果は 1 行目をそのまま先頭に残す
        /// (MCPToolFailure は 1 行目で失敗を見分ける)。
        /// </summary>
        static string ApplyWithNotes(StringBuilder notes, string text)
        {
            if (notes.Length == 0) return text;
            if (!text.StartsWith("Error:", StringComparison.Ordinal)) return notes + text;
            int nl = text.IndexOf('\n');
            return nl < 0
                ? text + "\n" + notes.ToString().TrimEnd()
                : text.Substring(0, nl + 1) + notes + text.Substring(nl + 1);
        }

        static long ApplyNow() => DateTime.UtcNow.Ticks;

        static double ApplySecs(long fromTicks, long toTicks) => ScriptChangeVerdict.Secs(fromTicks, toTicks);

        static string NullIfEmpty(string s) => string.IsNullOrEmpty(s) ? null : s;

        static bool SafeScriptCompilationFailed()
        {
            try { return EditorUtility.scriptCompilationFailed; }
            catch (Exception) { return false; }
        }
    }
}
