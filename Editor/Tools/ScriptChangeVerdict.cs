using System;
using System.Collections.Generic;

namespace AjisaiFlow.UnityAgent.Editor.Tools
{
    /// <summary>
    /// ApplyScriptChanges の判定 (#40)。Unity に依存しないので、回帰テストのハーネスが直接リンクする。
    ///
    /// 優先順位: コンパイルエラー → 読み込み済みとディスクの食い違い → 何かが変わった / コンパイルが走った
    /// → 何も起きなかった。Unity のコンパイルは決定的で、IL (と PDB) が同じなら MVID も同じになる。
    /// だから「コンパイルは走ったが出力が同じ」は LOADED に入れる (STALE でも NOT_IMPORTED でもない)。
    /// </summary>
    internal static class ScriptChangeVerdict
    {
        internal const string Loaded = "LOADED";
        internal const string CompileFailed = "COMPILE_FAILED";
        internal const string NotImported = "NOT_IMPORTED";
        internal const string StaleLoaded = "STALE_LOADED";
        internal const string Running = "RUNNING";
        internal const string Error = "ERROR";

        /// <summary>
        /// 1 アセンブリの前後。MVID の null は「読み込まれていない」または「読めない」。
        /// Ticks の 0 は「ファイルが無い」。
        /// </summary>
        internal struct AssemblyState
        {
            public string Name;
            public long BaseTicks, NowTicks;
            public string BaseLoadedMvid, NowLoadedMvid, BaseDiskMvid, NowDiskMvid;
        }

        /// <summary>
        /// ディスクの DLL と読み込み済みのモジュールが違う版。どちらかが分からないときは stale と言わない
        /// (読めない DLL や、ドメインに読み込まれないアセンブリを「古い」と誤報しないため)。
        /// </summary>
        internal static bool IsStale(AssemblyState a)
            => !string.IsNullOrEmpty(a.NowDiskMvid) && !string.IsNullOrEmpty(a.NowLoadedMvid)
               && !GuidEquals(a.NowDiskMvid, a.NowLoadedMvid);

        /// <summary>更新時刻、ディスクの MVID、読み込み済みの MVID のどれかが基準から動いた (増えた・消えたを含む)。</summary>
        internal static bool IsChanged(AssemblyState a)
            => a.BaseTicks != a.NowTicks
               || !GuidEquals(a.BaseDiskMvid, a.NowDiskMvid)
               || !GuidEquals(a.BaseLoadedMvid, a.NowLoadedMvid);

        internal static string Classify(bool compileStarted, bool compileFailed, int compilerErrorCount,
                                        IReadOnlyList<AssemblyState> assemblies)
        {
            if (compileFailed || compilerErrorCount > 0) return CompileFailed;

            bool changed = false;
            if (assemblies != null)
            {
                foreach (var a in assemblies)
                    if (IsStale(a)) return StaleLoaded;
                foreach (var a in assemblies)
                    if (IsChanged(a)) { changed = true; break; }
            }
            return changed || compileStarted ? Loaded : NotImported;
        }

        /// <summary>
        /// GUID の比較。書式 ("D" / "N" / 波括弧) と大文字小文字は問わない。両方 null なら等しい。
        /// GUID として読めない文字列は序数比較 (大文字小文字無視) に落とす。
        /// </summary>
        internal static bool GuidEquals(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
                return string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b);
            if (Guid.TryParse(a, out var ga) && Guid.TryParse(b, out var gb)) return ga == gb;
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        // ─────────────────────────────────────────────────────────────
        // 実行を終えるか・リロードの停止を解くか (時刻と旗だけで決まる部分)
        // ─────────────────────────────────────────────────────────────

        /// <summary>これより古い未完了の実行は諦めて ERROR で閉じる。</summary>
        internal const double AbandonAfterSeconds = 900;

        /// <summary>
        /// コンパイル成功のあとリロードが来なかったときに、「出力が同じでリロードが要らなかった」と
        /// 判断するまでの待ち。
        /// </summary>
        internal const double NoReloadGraceSeconds = 3;

        /// <summary>
        /// ディスクの DLL と読み込み済みが食い違っているとき、リロードが来るのをさらに待つ秒数。
        /// これを過ぎても来なければ STALE_LOADED と判定する。
        /// </summary>
        internal const double StaleReloadGraceSeconds = 5;

        /// <summary>リロード後、続けて走るコンパイルを拾うために idle を確かめる秒数。</summary>
        internal const double PostReloadSettleSeconds = 1;

        /// <summary>RUNNING を返す間だけリロードを止める上限。</summary>
        internal const double ReloadLockMaxSeconds = 3;

        /// <summary>結果を渡し終えてから、リロードの停止を解くまでの最短の tick 数と秒数。</summary>
        internal const int ReleaseAfterDeliveryTicks = 2;
        internal const double ReleaseAfterDeliverySeconds = 0.2;

        /// <summary>待っている呼び出しを、その期限からこれだけ過ぎたら捨てられたものと見る。</summary>
        internal const double LiveWaiterGraceSeconds = 2;

        /// <summary>
        /// 引き取ったコンパイル (呼び出しの時点で既に走っていた) の compilationFinished が実行の開始より
        /// 前に来ていると、パスを閉じる出来事がもう来ない。エディタがこの秒数 idle なら閉じる。
        /// </summary>
        internal const double AdoptedIdleCloseSeconds = 3;

        /// <summary>実行の時刻 (DateTime.UtcNow.Ticks、0 = まだ) と旗。</summary>
        internal struct RunClock
        {
            public long Started, RefreshEnd, LastCompileStart, CompileEnd, ReloadStart, ReloadEnd;
            public bool CompileStarted, CompileFailed, Adopted;
            public double SettleSeconds;
        }

        internal enum ApplyStep
        {
            /// <summary>まだ終えない。</summary>
            Wait,
            /// <summary>今の状態で判定を書く。</summary>
            Finalize,
            /// <summary>判定を書く。ただし食い違い (stale) があり KeepWaitingForStaleReload が true なら待つ。</summary>
            FinalizeUnlessStale,
        }

        internal static double Secs(long fromTicks, long toTicks) => (toTicks - fromTicks) / (double)TimeSpan.TicksPerSecond;

        internal static bool ShouldAbandon(in RunClock c, long now) => Secs(c.Started, now) > AbandonAfterSeconds;

        /// <summary>最後に始まったコンパイルのパスが、まだ終わっていない (終了もリロードも来ていない)。</summary>
        internal static bool CompilePassOpen(in RunClock c)
            => c.LastCompileStart > c.CompileEnd && c.ReloadEnd < c.LastCompileStart;

        /// <summary>コンパイルは成功したが、そのあとのリロードがまだ始まっていない。</summary>
        internal static bool ReloadPending(in RunClock c)
            => c.CompileEnd > 0 && !c.CompileFailed && !CompilePassOpen(c) && c.ReloadStart < c.CompileEnd;

        /// <summary>
        /// 判定を組み立てる前に待つ条件。Refresh() の中 / エディタが busy / この実行のためにリロードを止めている /
        /// コンパイルのパスが開いている。
        /// </summary>
        internal static bool Blocked(in RunClock c, bool editorBusy, bool reloadLockedForRun)
            => c.RefreshEnd == 0 || editorBusy || reloadLockedForRun || CompilePassOpen(c);

        /// <summary>
        /// 引き取ったコンパイルのパスが、閉じる出来事を待ったまま取り残されているか。
        /// <paramref name="idleSince"/> はエディタが idle になった時刻 (0 = busy)。
        /// </summary>
        internal static bool AdoptedPassStuck(in RunClock c, long idleSince, long now)
            => c.Adopted && c.CompileEnd == 0 && CompilePassOpen(c)
               && idleSince > 0 && Secs(idleSince, now) >= AdoptedIdleCloseSeconds;

        /// <summary>
        /// Blocked でないときの次の一手。コンパイル失敗 → すぐ判定 / 最後のコンパイルの後にリロードが済んだ →
        /// PostReloadSettleSeconds の後に判定 / それ以外は、コンパイル成功 (または Refresh) からの経過が
        /// 猶予 (NoReloadGraceSeconds または settle) を過ぎたら、食い違いが無ければ判定。
        /// </summary>
        internal static ApplyStep NextStep(in RunClock c, long now, out double sinceIdle, out double grace)
        {
            sinceIdle = 0;
            grace = 0;
            if (c.CompileStarted && c.CompileFailed && c.CompileEnd > 0) return ApplyStep.Finalize;

            if (c.ReloadEnd > 0 && c.ReloadEnd >= c.CompileEnd)
                return Secs(c.ReloadEnd, now) < PostReloadSettleSeconds ? ApplyStep.Wait : ApplyStep.Finalize;

            if (c.CompileStarted && c.CompileEnd > 0)
            {
                sinceIdle = Secs(c.CompileEnd, now);
                grace = NoReloadGraceSeconds;
            }
            else
            {
                sinceIdle = Secs(c.RefreshEnd, now);
                grace = c.SettleSeconds;
            }
            return sinceIdle < grace ? ApplyStep.Wait : ApplyStep.FinalizeUnlessStale;
        }

        /// <summary>FinalizeUnlessStale で食い違いがあるとき、リロードをまだ待つか。</summary>
        internal static bool KeepWaitingForStaleReload(double sinceIdle, double grace)
            => sinceIdle < grace + StaleReloadGraceSeconds;

        /// <summary>結果を待っている呼び出しがあるか。捨てられたコルーチンは期限 + LiveWaiterGraceSeconds で数えなくなる。</summary>
        internal static bool LiveCallWaiting(int waiters, long waitDeadline, long now)
            => waiters > 0 && Secs(waitDeadline, now) < LiveWaiterGraceSeconds;

        /// <summary>
        /// リロードの停止を解くか。待っていた呼び出しが結果を渡し終えて ReleaseAfterDeliveryTicks tick と
        /// ReleaseAfterDeliverySeconds 経った / 待っていた呼び出しが捨てられた / 止めてから ReloadLockMaxSeconds
        /// 経った、のどれか。<paramref name="doneTicks"/> と <paramref name="doneTick"/> は最後の呼び出しが
        /// 終わった時刻と tick 番号。
        /// </summary>
        internal static bool ShouldReleaseReloadLock(long now, long lockedAt, int waiters, long waitDeadline,
                                                     long doneTicks, int doneTick, int tick)
        {
            if (Secs(lockedAt, now) >= ReloadLockMaxSeconds) return true;
            if (waiters == 0)
                return doneTicks >= lockedAt
                       && unchecked(tick - doneTick) >= ReleaseAfterDeliveryTicks
                       && Secs(doneTicks, now) >= ReleaseAfterDeliverySeconds;
            return !LiveCallWaiting(waiters, waitDeadline, now);
        }
    }
}
