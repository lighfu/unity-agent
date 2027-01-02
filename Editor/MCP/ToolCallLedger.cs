using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// A bounded in-memory record of the MCP tool calls that reached Unity's main-thread queue
    /// (InProc and Bridge), keyed by callId (#37). A caller that timed out, gave up, or detached
    /// (ExecuteUnityTool detachAfterSeconds) reads the outcome later with GetToolCallResult instead
    /// of re-running a tool that may already have applied.
    ///
    /// "The caller stopped waiting" (<see cref="StopReason"/>) is kept apart from "abort": a call is
    /// aborted only while it is still queued (<see cref="CallState.CancelledBeforeStart"/>), and a
    /// running call keeps running and its result is kept here.
    ///
    /// Touches no Unity API, logger or tool class: the listener threads read it while the main
    /// thread is busy, and the regression harnesses link this file directly. Domain-reload
    /// carry-over lives in ToolCallLedgerReload (Unity only).
    /// </summary>
    internal static class ToolCallLedger
    {
        internal enum CallState { Queued, Running, Succeeded, Failed, CancelledBeforeStart, LostOnReload }

        /// <summary>Why the caller stopped waiting. Only the first reason is recorded.</summary>
        internal enum StopReason { None, Timeout, Detached, ClientGone }

        /// <summary>One call. Fields are guarded by the ledger lock; read them through the ledger.</summary>
        internal sealed class Record
        {
            internal string CallId;
            internal string ToolName;
            internal string Transport;
            internal int ArgChars;
            internal DateTime CreatedUtc;
            internal DateTime? StartedUtc;
            internal DateTime? FinishedUtc;
            internal CallState State;
            internal StopReason Stop;
            internal DateTime? StoppedUtc;
            /// <summary>Set for entries imported after a reload: whether the call had begun executing.</summary>
            internal bool WasStarted;
            // A script import or job can outlive its MCP call. Keep only the SessionState id.
            internal string ReceiptId;
            // Wire metadata for this response only. A later poll reads the actual receipt again.
            internal bool FollowPending;
            internal bool IsApply => string.Equals(ToolName, "ApplyScriptChanges", StringComparison.OrdinalIgnoreCase);
            internal string ReceiptKey => IsApply ? "resumeId" : "jobId";

            // Result payload (cleared when evicted for size).
            internal string ResultText;
            internal string ErrorMessage;
            internal string ErrorData;
            internal int ErrorCode;
            internal JNode Failure;
            internal byte[] ImageBytes;
            internal string ImageMimeType;
            internal bool ResultEvicted;
            /// <summary>Imported after a domain reload: the payload was not carried over.</summary>
            internal bool PayloadLostOnReload;
            internal long PayloadChars;
        }

        internal struct Answer
        {
            internal string Text;
            internal byte[] ImageBytes;
            internal string ImageMimeType;
        }

        internal const int DefaultMaxEntries = 64;
        internal const long DefaultMaxResultChars = 4L * 1024 * 1024;

        static readonly object _lock = new object();
        static readonly List<Record> _records = new List<Record>(); // oldest first
        static readonly Dictionary<string, Record> _byId = new Dictionary<string, Record>(StringComparer.Ordinal);
        static int _maxEntries = DefaultMaxEntries;
        static long _maxResultChars = DefaultMaxResultChars;
        static long _resultChars;
        static int _evictedCount;
        static Func<DateTime> _utcNow = () => DateTime.UtcNow;
        static long _idCounter;

        static readonly DateTime UnixEpoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// When this domain loaded. A callId issued before it (by wall clock) and not in the ledger was
        /// lost by a domain reload. ToolCallLedgerReload touches the class at load so this is accurate.
        /// </summary>
        internal static readonly DateTime DomainLoadedUtc = DateTime.UtcNow;

        // Explicit static constructor: no beforefieldinit, so calling any member (even one that
        // returns early) initializes DomainLoadedUtc at that moment.
        static ToolCallLedger() { }

        static DateTime Now => _utcNow().ToUniversalTime();

        // ─── Registration and state transitions ───

        /// <summary>
        /// A new id of the same shape as the Bridge's generateID ("c&lt;unix nanoseconds&gt;-&lt;n&gt;"), so both
        /// transports hand out interchangeable ids and an id can be dated against the last reload.
        /// </summary>
        internal static string NewCallId()
        {
            long nanos = (DateTime.UtcNow.Ticks - UnixEpoch.Ticks) * 100;
            long n = Interlocked.Increment(ref _idCounter);
            return "c" + nanos.ToString(CultureInfo.InvariantCulture) + "-" + n.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Adds a queued entry. A duplicate id replaces the older entry. A null or empty id
        /// registers nothing and returns null (every ledger method accepts a null record).
        /// </summary>
        internal static Record Register(string callId, string toolName, string transport, int argChars)
        {
            if (string.IsNullOrEmpty(callId)) return null;
            var record = new Record
            {
                CallId = callId,
                ToolName = toolName ?? "",
                Transport = transport ?? "",
                ArgChars = argChars,
                CreatedUtc = Now,
                State = CallState.Queued,
            };
            lock (_lock)
            {
                if (_byId.TryGetValue(callId, out var previous)) RemoveLocked(previous);
                _records.Add(record);
                _byId[callId] = record;
                EnforceCapsLocked(null);
            }
            return record;
        }

        /// <summary>
        /// The gate a main-thread pump passes before executing a call: false when the call was
        /// aborted while queued (it must not run), otherwise marks it running. A null record is true.
        /// </summary>
        internal static bool TryStart(Record r)
        {
            if (r == null) return true;
            lock (_lock)
            {
                if (IsFinal(r.State)) return false;
                r.State = CallState.Running;
                r.StartedUtc = Now;
                Monitor.PulseAll(_lock);
                return true;
            }
        }

        internal static void TrackReceipt(Record record, string tool, string receiptId)
        {
            if (record == null || string.IsNullOrEmpty(receiptId)) return;
            lock (_lock)
            {
                if (record.State == CallState.Running && string.Equals(record.ToolName, tool, StringComparison.OrdinalIgnoreCase))
                    record.ReceiptId ??= receiptId;
            }
        }

        // Unknown ids pass through to the tool's normal lookup. Never guess the newest run.
        internal static string ResolveReceiptId(string tool, string id)
        {
            if (string.IsNullOrEmpty(id)) return id;
            lock (_lock)
                return _byId.TryGetValue(id, out var record) && string.Equals(record.ToolName, tool, StringComparison.OrdinalIgnoreCase)
                    ? record.ReceiptId ?? id : id;
        }

        /// <summary>
        /// The caller stopped waiting for <paramref name="r"/>. Records the first reason only, and
        /// aborts the call when it is still queued and <paramref name="abortIfQueued"/> is set
        /// (a running call cannot be interrupted and keeps running). Returns the resulting state.
        /// </summary>
        internal static CallState StopWaiting(Record r, StopReason reason, bool abortIfQueued)
        {
            if (r == null) return CallState.Queued;
            lock (_lock)
            {
                if (!IsFinal(r.State))
                {
                    if (r.Stop == StopReason.None && reason != StopReason.None)
                    {
                        r.Stop = reason;
                        r.StoppedUtc = Now;
                    }
                    if (r.State == CallState.Queued && abortIfQueued)
                    {
                        r.State = CallState.CancelledBeforeStart;
                        r.FinishedUtc = Now;
                    }
                }
                Monitor.PulseAll(_lock);
                return r.State;
            }
        }

        /// <summary>
        /// <see cref="StopWaiting(Record, StopReason, bool)"/> by id, for the Bridge's detach frame.
        /// Returns the state name, or "unknown" when the id is not in the ledger.
        /// </summary>
        internal static string StopWaiting(string callId, StopReason reason, bool abortIfQueued)
        {
            Record r;
            lock (_lock)
            {
                if (string.IsNullOrEmpty(callId) || !_byId.TryGetValue(callId, out r)) return "unknown";
            }
            StopWaiting(r, reason, abortIfQueued);
            return StateName(r);
        }

        /// <summary>Queued → cancelled_before_start (server stop, Bridge disconnect or replacement).</summary>
        internal static bool AbortBeforeStart(Record r)
        {
            if (r == null) return false;
            lock (_lock)
            {
                if (r.State != CallState.Queued) return false;
                r.State = CallState.CancelledBeforeStart;
                r.FinishedUtc = Now;
                Monitor.PulseAll(_lock);
                return true;
            }
        }

        /// <summary>
        /// Stores a completed result. The first final outcome wins; completion after the call was
        /// cancelled before start is ignored. A tool failure (<paramref name="failure"/>) maps to Failed.
        /// </summary>
        internal static void CompleteSuccess(Record r, string text, JNode failure, byte[] imageBytes, string imageMimeType)
        {
            if (r == null) return;
            lock (_lock)
            {
                if (IsFinal(r.State)) return;
                r.State = failure != null ? CallState.Failed : CallState.Succeeded;
                r.FinishedUtc = Now;
                r.ResultText = text ?? "";
                r.Failure = failure;
                if (imageBytes != null && imageBytes.Length > 0)
                {
                    r.ImageBytes = imageBytes;
                    r.ImageMimeType = string.IsNullOrEmpty(imageMimeType) ? "image/png" : imageMimeType;
                }
                SetPayloadSizeLocked(r);
                EnforceCapsLocked(r);
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>Stores an error outcome. Same first-wins rule as <see cref="CompleteSuccess"/>.</summary>
        internal static void CompleteError(Record r, string message, string data, int code, JNode failure)
        {
            if (r == null) return;
            lock (_lock)
            {
                if (IsFinal(r.State)) return;
                r.State = CallState.Failed;
                r.FinishedUtc = Now;
                r.ErrorMessage = message ?? "Unknown error";
                r.ErrorData = data ?? "";
                r.ErrorCode = code;
                r.Failure = failure;
                SetPayloadSizeLocked(r);
                EnforceCapsLocked(r);
                Monitor.PulseAll(_lock);
            }
        }

        internal static bool IsFinal(CallState state)
            => state != CallState.Queued && state != CallState.Running;

        /// <summary>True while the call with this id is known and still queued or running.</summary>
        internal static bool IsPending(string callId)
        {
            string id = (callId ?? "").Trim();
            lock (_lock) return _byId.TryGetValue(id, out var r) && !IsFinal(r.State);
        }

        internal static CallState GetState(Record r)
        {
            if (r == null) return CallState.Queued;
            lock (_lock) return r.State;
        }

        internal static StopReason GetStop(Record r)
        {
            if (r == null) return StopReason.None;
            lock (_lock) return r.Stop;
        }

        // ─── Names and shared texts ───

        /// <summary>
        /// The state as reported to callers. A call whose caller timed out or went away and that then
        /// finished reads timed_out_then_*; a detached call finishes as plain succeeded / failed (the
        /// caller asked for the early reply) and is marked callerStoppedWaiting: detached instead.
        /// </summary>
        internal static string StateName(Record r)
        {
            if (r == null) return "unknown";
            lock (_lock)
            {
                bool timedOut = r.Stop == StopReason.Timeout || r.Stop == StopReason.ClientGone;
                switch (r.State)
                {
                    case CallState.Queued: return "queued";
                    case CallState.Running: return "running";
                    case CallState.Succeeded: return timedOut ? "timed_out_then_succeeded" : "succeeded";
                    case CallState.Failed: return timedOut ? "timed_out_then_failed" : "failed";
                    case CallState.CancelledBeforeStart: return "cancelled_before_start";
                    case CallState.LostOnReload: return "lost_on_reload";
                    default: return "unknown";
                }
            }
        }

        internal static string Explain(string state)
        {
            switch (state)
            {
                case "running": return "Unity is still executing it; the result will be kept";
                case "queued": return "it has not started yet and will still run";
                case "cancelled_before_start": return "it never started and was cancelled; it will not run, so re-running it is safe";
                case "lost_on_reload": return "a domain reload discarded it";
                case "succeeded": return "it finished successfully";
                case "failed": return "it finished with an error";
                case "timed_out_then_succeeded": return "it finished successfully after the caller stopped waiting";
                case "timed_out_then_failed": return "it finished with an error after the caller stopped waiting";
                default: return "the Unity Editor did not report the call's state";
            }
        }

        static string StopName(StopReason reason)
        {
            switch (reason)
            {
                case StopReason.Timeout: return "timeout";
                case StopReason.Detached: return "detached";
                case StopReason.ClientGone: return "client_gone";
                default: return "none";
            }
        }

        /// <summary>
        /// The -32001 data text. Must stay identical to the Bridge's timeoutData (main.go).
        /// </summary>
        internal static string DescribeTimeout(string target, string limitText, string callId, string state)
        {
            return $"Tool '{target}' did not complete within {limitText}.\n" +
                   $"callId: {callId}\n" +
                   $"state: {state} ({Explain(state)})\n" +
                   $"Read the outcome with ExecuteUnityTool(name:'GetToolCallResult', arguments:{{callId:'{callId}'}}) before re-running '{target}'. " +
                   "The call is not retried automatically.";
        }

        /// <summary>
        /// The reply to an ExecuteUnityTool call that detached (detachAfterSeconds). Must stay
        /// identical to the Bridge's detachedText (main.go).
        /// </summary>
        internal static string DescribeDetached(string target, string callId, string state, int seconds, int pollCap)
        {
            string head = $"callId: {callId}\n" +
                          $"tool: {target}\n" +
                          $"state: {state} ({Explain(state)})\n" +
                          $"detachedAfterSeconds: {seconds}\n";
            if (state == "cancelled_before_start")
                return head + "Unity was not connected, so the call was still waiting in the Bridge; it was dropped and will not run.";
            return head +
                   "The call was not cancelled. A tool that holds the Unity main thread cannot be interrupted; detaching only sends this reply early.\n" +
                   $"Poll with ExecuteUnityTool(name:'GetToolCallResult', arguments:{{callId:'{callId}', waitSeconds:{pollCap}}}). " +
                   $"Do not re-run '{target}' until it reports a final state.";
        }

        // ─── Lookup ───

        /// <summary>
        /// The answer to GetToolCallResult. With an id, the call's state and (when final) its result,
        /// waiting up to <paramref name="waitMs"/> for it to finish; without one, the recent calls,
        /// newest first. Blocks only on the ledger lock, never on Unity, so it is safe on a listener
        /// thread while the main thread is held.
        /// </summary>
        internal static Answer Lookup(string callId, int waitMs)
        {
            string id = (callId ?? "").Trim();
            lock (_lock)
            {
                if (id.Length == 0) return new Answer { Text = ListLocked() };
                if (!_byId.TryGetValue(id, out var r)) return new Answer { Text = NotFoundLocked(id) };
                if (waitMs > 0)
                {
                    var clock = Stopwatch.StartNew();
                    long remaining;
                    while (!IsFinal(r.State) && (remaining = waitMs - clock.ElapsedMilliseconds) > 0)
                        Monitor.Wait(_lock, (int)Math.Min(remaining, int.MaxValue));
                }
                var answer = new Answer { Text = DescribeLocked(r) };
                if (IsFinal(r.State) && r.ImageBytes != null)
                {
                    answer.ImageBytes = r.ImageBytes;
                    answer.ImageMimeType = r.ImageMimeType;
                }
                return answer;
            }
        }

        static string DescribeLocked(Record r)
        {
            DateTime now = Now;
            string state = StateName(r);
            var sb = new StringBuilder();
            sb.Append("callId: ").Append(r.CallId).Append('\n');
            sb.Append("tool: ").Append(r.ToolName).Append('\n');
            sb.Append("transport: ").Append(r.Transport).Append('\n');
            sb.Append("state: ").Append(state).Append(" (").Append(Explain(state)).Append(")\n");
            if (r.StartedUtc.HasValue)
            {
                sb.Append("queuedMs: ").Append(Ms(r.StartedUtc.Value - r.CreatedUtc)).Append('\n');
                sb.Append("runMs: ").Append(Ms((r.FinishedUtc ?? now) - r.StartedUtc.Value)).Append('\n');
            }
            sb.Append("elapsedMs: ").Append(Ms((r.FinishedUtc ?? now) - r.CreatedUtc)).Append('\n');
            if (r.Stop != StopReason.None)
            {
                sb.Append("callerStoppedWaiting: ").Append(StopName(r.Stop));
                if (r.StoppedUtc.HasValue) sb.Append(" (after ").Append(Ms(r.StoppedUtc.Value - r.CreatedUtc)).Append(" ms)");
                sb.Append('\n');
            }

            if (!string.IsNullOrEmpty(r.ReceiptId))
            {
                if (r.State == CallState.LostOnReload || r.PayloadLostOnReload || r.ResultEvicted)
                {
                    sb.Append("Check the result with ExecuteUnityTool(name:'").Append(r.IsApply ? "ApplyScriptChanges" : "GetJobResult")
                      .Append("', arguments:{").Append(r.ReceiptKey).Append(":'").Append(r.ReceiptId)
                      .Append("'}). Do not restart the operation to retrieve its result.");
                    return sb.ToString();
                }
                if (!IsFinal(r.State)) sb.Append(r.ReceiptKey).Append(": ").Append(r.ReceiptId).Append('\n');
            }

            switch (r.State)
            {
                case CallState.Queued:
                case CallState.Running:
                    sb.Append("Not finished; call again with waitSeconds to wait for it. Do not re-run the tool meanwhile.");
                    return sb.ToString();
                case CallState.CancelledBeforeStart:
                    sb.Append("The tool did not run.");
                    return sb.ToString();
                case CallState.LostOnReload:
                    sb.Append(r.WasStarted
                        ? "It was running when the domain reloaded; it may have partially applied. Check the project state before re-running it."
                        : "It had not started when the domain reloaded; it did not run.");
                    return sb.ToString();
            }

            if (r.PayloadLostOnReload)
            {
                sb.Append("The result text was not kept across the domain reload.");
                return sb.ToString();
            }
            if (r.ResultEvicted)
            {
                sb.Append("The result was evicted to keep the ledger within its size cap (only recent results are kept whole). " +
                          "Check the project state instead of re-running the tool.");
                return sb.ToString();
            }
            if (r.ImageBytes != null)
                sb.Append("image: ").Append(r.ImageMimeType).Append(", ").Append(r.ImageBytes.Length).Append(" bytes (attached)\n");
            sb.Append("--- result ---\n");
            if (r.ErrorMessage != null)
            {
                sb.Append("error: ").Append(r.ErrorMessage).Append('\n');
                sb.Append("errorCode: ").Append(r.ErrorCode.ToString(CultureInfo.InvariantCulture));
                if (!string.IsNullOrEmpty(r.ErrorData)) sb.Append('\n').Append("errorData: ").Append(r.ErrorData);
            }
            else sb.Append(r.ResultText ?? "");
            return sb.ToString();
        }

        static string NotFoundLocked(string id)
        {
            if (TryParseIssued(id, out DateTime issued) && issued < DomainLoadedUtc)
                return $"Error: callId '{Preview(id)}' was lost on domain reload (issued before the editor's last domain reload at " +
                       $"{DomainLoadedUtc.ToString("o", CultureInfo.InvariantCulture)}). Its outcome was not kept; check the project state before re-running.";
            return $"Error: unknown callId '{Preview(id)}'. It never reached Unity (for example it was cancelled while queued in the Bridge), " +
                   $"or it was evicted (the ledger keeps the last {_maxEntries} calls).\n" + ListLocked();
        }

        static string ListLocked()
        {
            DateTime now = Now;
            var sb = new StringBuilder();
            sb.Append("Recent MCP tool calls (newest first, ").Append(_records.Count).Append(" kept, domain loaded ")
              .Append(DomainLoadedUtc.ToString("o", CultureInfo.InvariantCulture)).Append("):");
            if (_records.Count == 0) sb.Append("\n(none)");
            for (int i = _records.Count - 1; i >= 0; i--)
            {
                var r = _records[i];
                double seconds = ((r.FinishedUtc ?? now) - r.CreatedUtc).TotalSeconds;
                sb.Append('\n').Append(r.CallId).Append("  ").Append(r.ToolName).Append("  ").Append(StateName(r))
                  .Append("  elapsed ").Append(Math.Max(0, seconds).ToString("0.0", CultureInfo.InvariantCulture)).Append('s');
                if (r.Stop != StopReason.None) sb.Append("  [caller stopped waiting: ").Append(StopName(r.Stop)).Append(']');
                if (!string.IsNullOrEmpty(r.ReceiptId)) sb.Append("  ").Append(r.ReceiptKey).Append(": ").Append(r.ReceiptId);
            }
            if (_evictedCount > 0)
                sb.Append('\n').Append(_evictedCount).Append(" older call(s) were evicted from the ledger.");
            return sb.ToString();
        }

        /// <summary>Reads the issue time out of a "c&lt;unix nanoseconds&gt;-&lt;n&gt;" id.</summary>
        static bool TryParseIssued(string id, out DateTime issued)
        {
            issued = default;
            if (id == null || id.Length < 4 || id[0] != 'c') return false;
            int dash = id.IndexOf('-');
            if (dash < 2 || dash == id.Length - 1) return false;
            if (!long.TryParse(id.Substring(1, dash - 1), NumberStyles.None, CultureInfo.InvariantCulture, out long nanos)) return false;
            if (!long.TryParse(id.Substring(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _)) return false;
            long ticks = nanos / 100;
            if (ticks > DateTime.MaxValue.Ticks - UnixEpoch.Ticks) return false;
            issued = UnixEpoch.AddTicks(ticks);
            return true;
        }

        /// <summary>An id as quoted back: cut at 96 chars so an absurd id cannot be echoed unbounded.</summary>
        static string Preview(string id) => id.Length > 96 ? id.Substring(0, 96) + "…" : id;

        static long Ms(TimeSpan span) => Math.Max(0, (long)span.TotalMilliseconds);

        // ─── Caps ───

        static void SetPayloadSizeLocked(Record r)
        {
            long size = (r.ResultText?.Length ?? 0) + (r.ErrorMessage?.Length ?? 0) + (r.ErrorData?.Length ?? 0);
            if (r.ImageBytes != null) size += (r.ImageBytes.LongLength + 2) / 3 * 4;
            _resultChars += size - r.PayloadChars;
            r.PayloadChars = size;
        }

        static void ClearPayloadLocked(Record r)
        {
            _resultChars -= r.PayloadChars;
            r.PayloadChars = 0;
            r.ResultText = null;
            r.ErrorMessage = null;
            r.ErrorData = null;
            r.Failure = null;
            r.ImageBytes = null;
            r.ImageMimeType = null;
        }

        static void RemoveLocked(Record r)
        {
            _records.Remove(r);
            if (_byId.TryGetValue(r.CallId, out var current) && ReferenceEquals(current, r)) _byId.Remove(r.CallId);
            _resultChars -= r.PayloadChars;
            r.PayloadChars = 0;
        }

        /// <summary>
        /// Evicts the oldest finished entries over the entry cap (queued or running entries are
        /// never evicted, so the list may overflow while they are in flight), then drops the
        /// payload of the oldest finished entries over the size budget. <paramref name="keep"/>
        /// (the result just stored) always stays whole.
        /// </summary>
        static void EnforceCapsLocked(Record keep)
        {
            for (int i = 0; _records.Count > _maxEntries && i < _records.Count;)
            {
                var r = _records[i];
                if (!IsFinal(r.State) || ReferenceEquals(r, keep)) { i++; continue; }
                RemoveLocked(r);
                _evictedCount++;
            }
            // Only a stored result grows the total. Registering or importing never drops a payload,
            // so a lone oversized newest result survives until the next result is stored.
            if (keep == null) return;
            for (int i = 0; _resultChars > _maxResultChars && i < _records.Count; i++)
            {
                var r = _records[i];
                if (ReferenceEquals(r, keep) || r.PayloadChars == 0) continue;
                ClearPayloadLocked(r);
                r.ResultEvicted = true;
            }
        }

        // ─── Domain reload carry-over (metadata only) ───

        /// <summary>The ledger's metadata as JSON for SessionState. Payloads are not carried over.</summary>
        internal static string ExportForReload()
        {
            lock (_lock)
            {
                var items = new List<JNode>();
                foreach (var r in _records)
                {
                    var fields = new List<(string, JNode)>
                    {
                        ("id", JNode.Str(r.CallId)),
                        ("tool", JNode.Str(r.ToolName)),
                        ("transport", JNode.Str(r.Transport)),
                        ("state", JNode.Str(r.State.ToString())),
                        ("wasStarted", JNode.Bool(r.WasStarted || r.StartedUtc.HasValue)),
                        ("created", JNode.Str(Iso(r.CreatedUtc))),
                        ("stop", JNode.Str(r.Stop.ToString())),
                    };
                    if (r.StartedUtc.HasValue) fields.Add(("started", JNode.Str(Iso(r.StartedUtc.Value))));
                    if (r.FinishedUtc.HasValue) fields.Add(("finished", JNode.Str(Iso(r.FinishedUtc.Value))));
                    if (r.StoppedUtc.HasValue) fields.Add(("stopped", JNode.Str(Iso(r.StoppedUtc.Value))));
                    if (!string.IsNullOrEmpty(r.ReceiptId)) fields.Add(("receiptId", JNode.Str(r.ReceiptId)));
                    items.Add(JNode.Obj(fields.ToArray()));
                }
                return JNode.Arr(items.ToArray()).ToJson();
            }
        }

        /// <summary>
        /// Restores metadata exported before a domain reload. Queued and running entries become
        /// lost_on_reload (keeping whether they had started); final entries keep their state with a
        /// note that the result text was not kept. Entries already present win. Malformed input is ignored.
        /// </summary>
        internal static void ImportAfterReload(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return;
            JNode root;
            try { root = JNode.Parse(json); }
            catch { return; }
            if (root == null || root.Type != JNode.JType.Array) return;
            lock (_lock)
            {
                var imported = new List<Record>();
                foreach (var item in root.AsArray)
                {
                    try
                    {
                        if (item == null || item.Type != JNode.JType.Object) continue;
                        string id = item["id"].AsString;
                        if (string.IsNullOrEmpty(id) || _byId.ContainsKey(id)) continue;
                        if (!Enum.TryParse(item["state"].AsString ?? "", out CallState state)) continue;
                        Enum.TryParse(item["stop"].AsString ?? "", out StopReason stop);
                        var r = new Record
                        {
                            CallId = id,
                            ToolName = item["tool"].AsString ?? "",
                            Transport = item["transport"].AsString ?? "",
                            CreatedUtc = ParseIso(item["created"].AsString) ?? DomainLoadedUtc,
                            StartedUtc = ParseIso(item["started"].AsString),
                            FinishedUtc = ParseIso(item["finished"].AsString),
                            StoppedUtc = ParseIso(item["stopped"].AsString),
                            Stop = stop,
                            WasStarted = item["wasStarted"].AsBool || state == CallState.Running,
                            ReceiptId = item["receiptId"].AsString,
                        };
                        if (IsFinal(state))
                        {
                            r.State = state;
                            r.PayloadLostOnReload = state == CallState.Succeeded || state == CallState.Failed;
                        }
                        else
                        {
                            r.State = CallState.LostOnReload;
                            r.FinishedUtc = DomainLoadedUtc;
                        }
                        imported.Add(r);
                    }
                    catch { }
                }
                // Older than anything registered since the reload: insert at the front, in order.
                _records.InsertRange(0, imported);
                foreach (var r in imported) _byId[r.CallId] = r;
                EnforceCapsLocked(null);
                Monitor.PulseAll(_lock);
            }
        }

        static string Iso(DateTime utc) => utc.ToString("o", CultureInfo.InvariantCulture);

        static DateTime? ParseIso(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            return DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var value)
                ? value.ToUniversalTime()
                : (DateTime?)null;
        }

        // ─── Test seams ───

        internal static void ConfigureForTests(int maxEntries, long maxResultChars, Func<DateTime> utcNow)
        {
            if (maxEntries < 1 || maxResultChars < 1) throw new ArgumentOutOfRangeException();
            lock (_lock)
            {
                _records.Clear();
                _byId.Clear();
                _resultChars = 0;
                _evictedCount = 0;
                _maxEntries = maxEntries;
                _maxResultChars = maxResultChars;
                _utcNow = utcNow ?? (() => DateTime.UtcNow);
            }
        }

        internal static void ResetForTests() => ConfigureForTests(DefaultMaxEntries, DefaultMaxResultChars, null);
    }
}
