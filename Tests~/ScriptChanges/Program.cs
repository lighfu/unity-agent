using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using AjisaiFlow.UnityAgent.Editor.Tools;
using State = AjisaiFlow.UnityAgent.Editor.Tools.ScriptChangeVerdict.AssemblyState;

// ApplyScriptChanges (#40) の Unity に依存しない部分: ディスク上の DLL から MVID を読む読み取り器と、
// 判定の優先順位。読み取り器は System.Reflection.Metadata を答え合わせに使う (Unity 側には無い)。
internal static class Program
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition) throw new Exception(message);
    }

    private static void Main()
    {
        string scratch = Path.Combine(Path.GetTempPath(), "unityagent-scriptchanges-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(scratch);
        try
        {
            OwnAssembly();
            CoreLibrary();
            RuntimeDirectoryMatchesMetadataReader();
            MalformedInput(scratch);
            OpenWhileWritable(scratch);
            Verdicts();
            FinalizeRules();
            ReloadLockRules();
        }
        finally
        {
            try { Directory.Delete(scratch, true); } catch (Exception) { /* best effort */ }
        }
        Console.WriteLine($"ScriptChanges: {_checks} checks passed.");
    }

    private static PEMagic Magic(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        return pe.PEHeaders.PEHeader.Magic;
    }

    // ── reader ──

    private static void OwnAssembly()
    {
        string path = typeof(Program).Assembly.Location;
        Check(Magic(path) == PEMagic.PE32, "The harness DLL is expected to be PE32 (AnyCPU IL).");
        Check(AssemblyMvidReader.TryReadMvid(path, out var mvid, out string error), "Reading the harness DLL failed: " + error);
        Check(error == null, "A successful read must not report an error.");
        Check(mvid == typeof(Program).Module.ModuleVersionId, $"PE32 MVID mismatch: read {mvid}, loaded {typeof(Program).Module.ModuleVersionId}.");
    }

    private static void CoreLibrary()
    {
        string path = typeof(object).Assembly.Location;
        Check(!string.IsNullOrEmpty(path) && File.Exists(path), "System.Private.CoreLib has no file location.");
        Check(Magic(path) == PEMagic.PE32Plus, "System.Private.CoreLib is expected to be PE32+ (ReadyToRun).");
        Check(AssemblyMvidReader.TryReadMvid(path, out var mvid, out string error), "Reading CoreLib failed: " + error);
        Check(mvid == typeof(object).Module.ModuleVersionId, $"PE32+ MVID mismatch: read {mvid}, loaded {typeof(object).Module.ModuleVersionId}.");
    }

    /// <summary>
    /// Every DLL next to CoreLib: managed ones must give the same MVID as System.Reflection.Metadata,
    /// native ones must be refused without throwing.
    /// </summary>
    private static void RuntimeDirectoryMatchesMetadataReader()
    {
        string dir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        int managed = 0, native = 0;
        foreach (string path in Directory.GetFiles(dir, "*.dll"))
        {
            Guid? expected = null;
            try
            {
                using var stream = File.OpenRead(path);
                using var pe = new PEReader(stream);
                if (pe.HasMetadata)
                {
                    var md = pe.GetMetadataReader();
                    expected = md.GetGuid(md.GetModuleDefinition().Mvid);
                }
            }
            catch (BadImageFormatException)
            {
                expected = null;
            }

            bool ok = AssemblyMvidReader.TryReadMvid(path, out var mvid, out string error);
            if (expected.HasValue)
            {
                managed++;
                Check(ok, $"{Path.GetFileName(path)}: managed DLL refused ({error}).");
                Check(mvid == expected.Value, $"{Path.GetFileName(path)}: read {mvid}, System.Reflection.Metadata says {expected.Value}.");
            }
            else
            {
                native++;
                Check(!ok && !string.IsNullOrEmpty(error) && mvid == Guid.Empty, $"{Path.GetFileName(path)}: a DLL without metadata must be refused.");
            }
        }
        Check(managed >= 50, $"Expected many managed DLLs in the runtime directory, found {managed}.");
        Console.WriteLine($"  runtime directory: {managed} managed DLLs matched, {native} without metadata refused");
    }

    private static void MalformedInput(string scratch)
    {
        void Refused(string path, string what)
        {
            bool ok;
            Guid mvid;
            string error;
            try
            {
                ok = AssemblyMvidReader.TryReadMvid(path, out mvid, out error);
            }
            catch (Exception ex)
            {
                throw new Exception($"{what}: the reader threw {ex.GetType().Name} instead of returning false.");
            }
            Check(!ok, what + ": must return false.");
            Check(mvid == Guid.Empty, what + ": must leave the MVID empty.");
            Check(!string.IsNullOrEmpty(error), what + ": must explain the failure.");
        }

        Refused(Path.Combine(scratch, "missing.dll"), "missing file");
        Refused(Path.Combine(scratch, "missing-dir", "x.dll"), "missing directory");
        Refused(null, "null path");
        Refused("", "empty path");

        string text = Path.Combine(scratch, "text.dll");
        File.WriteAllText(text, "this is not a portable executable, just some text that is long enough to have an e_lfanew field.");
        Refused(text, "text file");

        string empty = Path.Combine(scratch, "empty.dll");
        File.WriteAllBytes(empty, new byte[0]);
        Refused(empty, "empty file");

        byte[] own = File.ReadAllBytes(typeof(Program).Assembly.Location);
        foreach (int length in new[] { 2, 0x40, 200, 512, own.Length / 2, own.Length - 16 })
        {
            string truncated = Path.Combine(scratch, $"truncated-{length}.dll");
            File.WriteAllBytes(truncated, own.AsSpan(0, length).ToArray());
            // A copy cut near the end can still hold the whole metadata; it must then read correctly.
            if (AssemblyMvidReader.TryReadMvid(truncated, out var partial, out _))
                Check(partial == typeof(Program).Module.ModuleVersionId, $"truncated copy ({length} bytes) read a wrong MVID.");
            else
                Refused(truncated, $"truncated copy ({length} bytes)");
        }
        Refused(Path.Combine(scratch, "truncated-200.dll"), "first 200 bytes");
        Refused(Path.Combine(scratch, $"truncated-{own.Length / 2}.dll"), "first half");

        var random = new Random(40);
        for (int i = 0; i < 64; i++)
        {
            byte[] noise = new byte[random.Next(0, 4096)];
            random.NextBytes(noise);
            // Half of them start like a PE so the reader goes deeper before failing.
            if (i % 2 == 0 && noise.Length >= 0x44)
            {
                noise[0] = (byte)'M';
                noise[1] = (byte)'Z';
                BitConverter.GetBytes(0x40).CopyTo(noise, 0x3C);
                noise[0x40] = (byte)'P';
                noise[0x41] = (byte)'E';
                noise[0x42] = 0;
                noise[0x43] = 0;
            }
            string path = Path.Combine(scratch, $"random-{i}.dll");
            File.WriteAllBytes(path, noise);
            Refused(path, $"random bytes #{i}");
        }

        // Corrupt single fields of a real image: the reader may fail, but must never throw or misread.
        for (int offset = 0; offset < Math.Min(own.Length, 4096); offset += 7)
        {
            byte[] copy = (byte[])own.Clone();
            copy[offset] ^= 0xFF;
            string path = Path.Combine(scratch, "flipped.dll");
            File.WriteAllBytes(path, copy);
            try
            {
                AssemblyMvidReader.TryReadMvid(path, out _, out _);
            }
            catch (Exception ex)
            {
                throw new Exception($"flipped byte at {offset}: the reader threw {ex.GetType().Name}.");
            }
            _checks++;
        }
    }

    /// <summary>Unity may be writing the DLL while it is read: a file open for writing must still be readable.</summary>
    private static void OpenWhileWritable(string scratch)
    {
        string path = Path.Combine(scratch, "locked.dll");
        File.Copy(typeof(Program).Assembly.Location, path);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Check(AssemblyMvidReader.TryReadMvid(path, out var mvid, out string error), "A DLL held open for writing must be readable: " + error);
            Check(mvid == typeof(Program).Module.ModuleVersionId, "A DLL held open for writing gave a wrong MVID.");
        }
    }

    // ── verdicts ──

    private const string A = "7c1f0a52-0000-4000-8000-000000000001";
    private const string B = "02ab0a52-0000-4000-8000-000000000002";
    private const string C = "c3c30a52-0000-4000-8000-000000000003";

    private static State Asm(string name, long baseTicks, long nowTicks, string baseLoaded, string nowLoaded, string baseDisk, string nowDisk)
        => new State
        {
            Name = name,
            BaseTicks = baseTicks,
            NowTicks = nowTicks,
            BaseLoadedMvid = baseLoaded,
            NowLoadedMvid = nowLoaded,
            BaseDiskMvid = baseDisk,
            NowDiskMvid = nowDisk,
        };

    private static string Classify(bool started, bool failed, int errors, params State[] states)
        => ScriptChangeVerdict.Classify(started, failed, errors, new List<State>(states));

    private static void Verdicts()
    {
        var rebuiltAndLoaded = Asm("X", 1, 2, A, B, A, B);
        var untouched = Asm("Y", 5, 5, C, C, C, C);
        var diskNewLoadedOld = Asm("X", 1, 2, A, A, A, B);

        Check(Classify(true, false, 3, rebuiltAndLoaded) == ScriptChangeVerdict.CompileFailed,
            "Compiler errors win even when DLLs changed.");
        Check(Classify(true, true, 0, untouched) == ScriptChangeVerdict.CompileFailed,
            "A failed compile without counted messages is still COMPILE_FAILED.");
        Check(Classify(true, true, 0, diskNewLoadedOld) == ScriptChangeVerdict.CompileFailed,
            "COMPILE_FAILED outranks STALE_LOADED.");

        Check(Classify(true, false, 0, diskNewLoadedOld, untouched) == ScriptChangeVerdict.StaleLoaded,
            "Disk new and loaded old is STALE_LOADED.");
        Check(Classify(false, false, 0, diskNewLoadedOld) == ScriptChangeVerdict.StaleLoaded,
            "An externally replaced DLL is STALE_LOADED without any compile.");
        Check(Classify(true, false, 0, rebuiltAndLoaded, diskNewLoadedOld) == ScriptChangeVerdict.StaleLoaded,
            "One stale assembly makes the whole run STALE_LOADED.");

        Check(Classify(true, false, 0, rebuiltAndLoaded, untouched) == ScriptChangeVerdict.Loaded,
            "Loaded == disk with changes is LOADED.");
        Check(Classify(false, false, 0, rebuiltAndLoaded) == ScriptChangeVerdict.Loaded,
            "Changes without a seen compile start (e.g. a fast compile inside Refresh) are LOADED.");
        Check(Classify(true, false, 0, untouched) == ScriptChangeVerdict.Loaded,
            "A compile with identical output is LOADED.");
        Check(Classify(false, false, 0, untouched) == ScriptChangeVerdict.NotImported,
            "Nothing started and nothing changed is NOT_IMPORTED.");
        Check(Classify(false, false, 0) == ScriptChangeVerdict.NotImported, "No assemblies and no compile is NOT_IMPORTED.");
        Check(ScriptChangeVerdict.Classify(false, false, 0, null) == ScriptChangeVerdict.NotImported, "A null list is NOT_IMPORTED.");

        // Not loaded (or loaded twice under one name) is never stale.
        var notLoaded = Asm("Z", 1, 2, null, null, A, B);
        Check(!ScriptChangeVerdict.IsStale(notLoaded), "An assembly that is not loaded is not stale.");
        Check(Classify(true, false, 0, notLoaded) == ScriptChangeVerdict.Loaded, "A rebuilt assembly that is not loaded is LOADED, not STALE.");
        var unreadable = Asm("Z", 1, 2, A, A, A, null);
        Check(!ScriptChangeVerdict.IsStale(unreadable), "An unreadable disk DLL is not stale.");
        Check(!ScriptChangeVerdict.IsStale(Asm("Z", 1, 2, A, "", A, B)), "An empty loaded MVID counts as not loaded.");

        // Appeared and vanished assemblies are changes.
        Check(ScriptChangeVerdict.IsChanged(Asm("N", 0, 9, null, B, null, B)), "A new assembly is a change.");
        Check(ScriptChangeVerdict.IsChanged(Asm("G", 9, 0, A, null, A, null)), "A vanished assembly is a change.");
        Check(ScriptChangeVerdict.IsChanged(Asm("T", 1, 2, A, A, A, A)), "A newer write time alone is a change.");
        Check(ScriptChangeVerdict.IsChanged(Asm("M", 1, 1, A, B, A, B)), "A new MVID with the same write time is a change.");
        Check(!ScriptChangeVerdict.IsChanged(untouched), "Identical before and after is no change.");

        // GUID comparison ignores case and format.
        string upper = B.ToUpperInvariant();
        string compact = Guid.Parse(B).ToString("N");
        string braces = Guid.Parse(B).ToString("B");
        Check(ScriptChangeVerdict.GuidEquals(B, upper) && ScriptChangeVerdict.GuidEquals(B, compact) && ScriptChangeVerdict.GuidEquals(braces, upper),
            "GUID comparison must ignore case and format.");
        Check(!ScriptChangeVerdict.GuidEquals(A, B), "Different GUIDs differ.");
        Check(ScriptChangeVerdict.GuidEquals(null, "") && !ScriptChangeVerdict.GuidEquals(null, A), "Null and empty both mean none.");
        Check(!ScriptChangeVerdict.IsStale(Asm("X", 1, 2, A, upper, A, compact)), "Loaded and disk MVIDs in different formats are the same version.");
        Check(!ScriptChangeVerdict.IsChanged(Asm("X", 1, 1, A, A.ToUpperInvariant(), Guid.Parse(A).ToString("N"), A)),
            "Re-formatted MVIDs are not a change.");
    }
    // ── timing rules (TryFinalizeApply / GuardApplyReloadLock) ──

    private const long T0 = 638_000_000_000_000_000;

    private static long At(double seconds) => T0 + (long)Math.Round(seconds * TimeSpan.TicksPerSecond);

    private static ScriptChangeVerdict.ApplyStep Step(ScriptChangeVerdict.RunClock c, double nowSeconds)
        => ScriptChangeVerdict.NextStep(c, At(nowSeconds), out _, out _);

    private static void FinalizeRules()
    {
        const ScriptChangeVerdict.ApplyStep Wait = ScriptChangeVerdict.ApplyStep.Wait;
        const ScriptChangeVerdict.ApplyStep Finalize = ScriptChangeVerdict.ApplyStep.Finalize;
        const ScriptChangeVerdict.ApplyStep Unless = ScriptChangeVerdict.ApplyStep.FinalizeUnlessStale;

        // Abandon strictly after 900 s.
        var c = new ScriptChangeVerdict.RunClock { Started = At(0), RefreshEnd = At(1), SettleSeconds = 3 };
        Check(!ScriptChangeVerdict.ShouldAbandon(c, At(ScriptChangeVerdict.AbandonAfterSeconds)), "Exactly 900 s is not abandoned yet.");
        Check(ScriptChangeVerdict.ShouldAbandon(c, At(ScriptChangeVerdict.AbandonAfterSeconds + 0.001)), "Past 900 s is abandoned.");

        // Blocked while inside Refresh(), busy, locked for this run, or a pass is open.
        Check(!ScriptChangeVerdict.Blocked(c, false, false), "An idle run after Refresh is not blocked.");
        Check(ScriptChangeVerdict.Blocked(new ScriptChangeVerdict.RunClock { Started = At(0) }, false, false), "RefreshEnd == 0 (inside Refresh) blocks.");
        Check(ScriptChangeVerdict.Blocked(c, true, false), "A busy editor blocks.");
        Check(ScriptChangeVerdict.Blocked(c, false, true), "A reload lock held for this run blocks.");

        // Settle without a compile: NOT_IMPORTED candidate exactly at the settle boundary.
        Check(Step(c, 3.999) == Wait, "Before settleSeconds after Refresh, wait.");
        Check(Step(c, 4) == Unless, "At settleSeconds after Refresh, finalize unless stale.");
        Check(ScriptChangeVerdict.NextStep(c, At(4), out double since, out double grace) == Unless && since == 3 && grace == 3,
            "The settle step reports time since Refresh and the settle grace.");
        Check(ScriptChangeVerdict.KeepWaitingForStaleReload(since, grace), "Stale right at the grace keeps waiting for the reload.");
        Check(ScriptChangeVerdict.KeepWaitingForStaleReload(grace + ScriptChangeVerdict.StaleReloadGraceSeconds - 0.001, grace),
            "Stale just before the stale grace keeps waiting.");
        Check(!ScriptChangeVerdict.KeepWaitingForStaleReload(grace + ScriptChangeVerdict.StaleReloadGraceSeconds, grace),
            "At the stale grace, stop waiting (STALE_LOADED).");
        var zeroSettle = new ScriptChangeVerdict.RunClock { Started = At(0), RefreshEnd = At(1), SettleSeconds = 0 };
        Check(Step(zeroSettle, 1) == Unless, "settleSeconds 0 decides immediately.");

        // A compile pass: open until compilationFinished.
        var compiling = new ScriptChangeVerdict.RunClock
        {
            Started = At(0), RefreshEnd = At(1), CompileStarted = true, LastCompileStart = At(2), SettleSeconds = 3,
        };
        Check(ScriptChangeVerdict.CompilePassOpen(compiling), "A started pass without an end is open.");
        Check(ScriptChangeVerdict.Blocked(compiling, false, false), "An open pass blocks.");
        Check(!ScriptChangeVerdict.ReloadPending(compiling), "No reload is pending while the pass is open.");

        // Failed compile: finalize immediately, no reload wait.
        var failed = compiling;
        failed.CompileEnd = At(5);
        failed.CompileFailed = true;
        Check(!ScriptChangeVerdict.CompilePassOpen(failed), "A finished pass is closed.");
        Check(!ScriptChangeVerdict.ReloadPending(failed), "A failed compile has no pending reload.");
        Check(Step(failed, 5) == Finalize, "COMPILE_FAILED is decided without waiting for a reload.");

        // Successful compile: reload pending; no-reload grace measured from the compile end.
        var succeeded = compiling;
        succeeded.CompileEnd = At(5);
        Check(ScriptChangeVerdict.ReloadPending(succeeded), "A successful compile without a reload has a reload pending.");
        Check(Step(succeeded, 5 + ScriptChangeVerdict.NoReloadGraceSeconds - 0.001) == Wait, "Just before the no-reload grace, wait.");
        Check(ScriptChangeVerdict.NextStep(succeeded, At(5 + ScriptChangeVerdict.NoReloadGraceSeconds), out since, out grace) == Unless
              && grace == ScriptChangeVerdict.NoReloadGraceSeconds && since == ScriptChangeVerdict.NoReloadGraceSeconds,
            "Exactly at the no-reload grace (from the compile end, not the Refresh), finalize unless stale.");

        // Reload started: no longer pending; reload ended: settle PostReloadSettleSeconds.
        var reloading = succeeded;
        reloading.ReloadStart = At(6);
        Check(!ScriptChangeVerdict.ReloadPending(reloading), "A started reload is not pending.");
        var reloaded = reloading;
        reloaded.ReloadEnd = At(9);
        Check(Step(reloaded, 9 + ScriptChangeVerdict.PostReloadSettleSeconds - 0.001) == Wait, "Just after the reload, wait for a follow-up compile.");
        Check(Step(reloaded, 9 + ScriptChangeVerdict.PostReloadSettleSeconds) == Finalize, "After the post-reload settle, finalize.");

        // A pass reopened after the reload (e.g. a follow-up compile) blocks again until it finishes.
        var reopened = reloaded;
        reopened.LastCompileStart = At(9.5);
        Check(ScriptChangeVerdict.CompilePassOpen(reopened), "A compile started after the reload reopens the pass.");
        Check(ScriptChangeVerdict.Blocked(reopened, false, false), "A reopened pass blocks finalizing.");
        reopened.CompileEnd = At(11);
        Check(!ScriptChangeVerdict.CompilePassOpen(reopened), "The reopened pass closes at its compilationFinished.");
        Check(ScriptChangeVerdict.ReloadPending(reopened), "A second successful compile has its own reload pending.");
        Check(Step(reopened, 12) == Wait, "After the second compile, the old reload does not finalize; wait for the grace.");
        reopened.ReloadStart = At(12);
        reopened.ReloadEnd = At(14);
        Check(Step(reopened, 15) == Finalize, "The second reload finalizes after its settle.");

        // A reload that ends a pass without compilationFinished (domain replaced mid-compile) closes the pass.
        var cut = compiling;
        cut.ReloadStart = At(3);
        cut.ReloadEnd = At(4);
        Check(!ScriptChangeVerdict.CompilePassOpen(cut), "A reload after the pass start closes the pass.");
        Check(Step(cut, 5) == Finalize, "A run whose pass was ended by a reload finalizes after the settle.");

        // Adopted compile whose compilationFinished came before the run: closed after the idle grace.
        var adopted = new ScriptChangeVerdict.RunClock
        {
            Started = At(0), RefreshEnd = At(0), CompileStarted = true, LastCompileStart = At(0), Adopted = true, SettleSeconds = 3,
        };
        Check(!ScriptChangeVerdict.AdoptedPassStuck(adopted, 0, At(100)), "A busy editor never counts as stuck.");
        Check(!ScriptChangeVerdict.AdoptedPassStuck(adopted, At(1), At(1 + ScriptChangeVerdict.AdoptedIdleCloseSeconds - 0.001)),
            "Just before the idle grace, the adopted pass is not stuck.");
        Check(ScriptChangeVerdict.AdoptedPassStuck(adopted, At(1), At(1 + ScriptChangeVerdict.AdoptedIdleCloseSeconds)),
            "At the idle grace, the adopted pass is stuck.");
        var notAdopted = adopted;
        notAdopted.Adopted = false;
        Check(!ScriptChangeVerdict.AdoptedPassStuck(notAdopted, At(1), At(100)), "Only adopted runs are closed by idleness.");
        var adoptedFinished = adopted;
        adoptedFinished.CompileEnd = At(2);
        Check(!ScriptChangeVerdict.AdoptedPassStuck(adoptedFinished, At(2), At(100)), "An adopted pass that saw compilationFinished is not stuck.");
        var adoptedReloaded = adopted;
        adoptedReloaded.ReloadStart = At(2);
        adoptedReloaded.ReloadEnd = At(3);
        Check(!ScriptChangeVerdict.AdoptedPassStuck(adoptedReloaded, At(3), At(100)), "An adopted pass closed by a reload is not stuck.");
        Check(Step(adoptedReloaded, 4) == Finalize, "An adopted compile followed by a reload finalizes after the settle.");
    }

    private static void ReloadLockRules()
    {
        long locked = At(10);
        double cap = ScriptChangeVerdict.ReloadLockMaxSeconds;

        // Waiting call still live: hold until the cap.
        Check(!ScriptChangeVerdict.ShouldReleaseReloadLock(At(10 + cap - 0.001), locked, 1, At(50), 0, 0, 100),
            "A live waiter keeps the lock just before the cap.");
        Check(ScriptChangeVerdict.ShouldReleaseReloadLock(At(10 + cap), locked, 1, At(50), 0, 0, 100),
            "The lock is released at the 3 s cap even with a live waiter.");

        // Delivered: needs 2 ticks AND 0.2 s after the last waiter finished, after the lock was taken.
        long done = At(10.5);
        Check(!ScriptChangeVerdict.ShouldReleaseReloadLock(At(10.5 + 0.2), locked, 0, At(50), done, 7, 8),
            "One tick after delivery is not enough.");
        Check(!ScriptChangeVerdict.ShouldReleaseReloadLock(At(10.5 + 0.199), locked, 0, At(50), done, 7, 9),
            "Two ticks but under 0.2 s is not enough.");
        Check(ScriptChangeVerdict.ShouldReleaseReloadLock(At(10.5 + 0.2), locked, 0, At(50), done, 7, 9),
            "Two ticks and 0.2 s after delivery releases.");
        Check(ScriptChangeVerdict.ShouldReleaseReloadLock(At(10.5 + 0.2), locked, 0, At(50), done, int.MaxValue, unchecked(int.MaxValue + 2)),
            "The tick difference survives wrap-around.");
        Check(!ScriptChangeVerdict.ShouldReleaseReloadLock(At(11), locked, 0, At(50), At(9), 0, 100),
            "A delivery before the lock was taken does not release it (wait for the RUNNING reply).");

        // Waiter abandoned: deadline + 2 s.
        long deadline = At(10.2);
        double g = ScriptChangeVerdict.LiveWaiterGraceSeconds;
        Check(ScriptChangeVerdict.LiveCallWaiting(1, deadline, At(10.2 + g - 0.001)), "A waiter is live until deadline + 2 s.");
        Check(!ScriptChangeVerdict.LiveCallWaiting(1, deadline, At(10.2 + g)), "A waiter past deadline + 2 s is abandoned.");
        Check(!ScriptChangeVerdict.LiveCallWaiting(0, At(100), At(0)), "No waiters is never live.");
        // Lock taken at 10.1 s, waiter deadline 10.2 s: abandoned at 12.2 s, before the 13.1 s cap.
        Check(!ScriptChangeVerdict.ShouldReleaseReloadLock(At(12.2 - 0.001), At(10.1), 1, deadline, 0, 0, 100),
            "A live waiter before its abandonment keeps the lock.");
        Check(ScriptChangeVerdict.ShouldReleaseReloadLock(At(12.2), At(10.1), 1, deadline, 0, 0, 100),
            "An abandoned waiter (deadline + 2 s) releases the lock before the cap.");
    }
}
