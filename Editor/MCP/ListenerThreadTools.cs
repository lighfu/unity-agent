using System;
using System.Collections.Generic;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// The short list of tools that are answered on the MCP listener side (InProc: the request's
    /// thread-pool thread; Bridge: a thread-pool thread handed the call by the reader) instead of
    /// being queued for the main thread.
    ///
    /// These exist to be useful precisely when the main thread is not available — a modal
    /// dialog is up, a domain reload is pending, the VRChat SDK is building — so queuing them would
    /// give them the same fate as the calls they are meant to diagnose or unblock. Both transports
    /// consult this before their stall check, so the set stays identical between InProc and Bridge.
    ///
    /// Every tool here must touch no Unity API and raise no UI event. Anything that needs the
    /// main thread does not belong in this list.
    /// </summary>
    internal static class ListenerThreadTools
    {
        // Fail closed until a main-thread startup/pump or settings setter publishes a gate.
        // Listener threads must never touch AgentSettings' mutable sets or lazy SettingsStore.
        static volatile string _readerGateError = "Tool 'ReadUnityToolResultPage' access settings have not been initialized.";
        static volatile string _scriptJobGateError = "Tool 'GetJobResult' access settings have not been initialized.";
        static volatile string _callResultGateError = "Tool '" + CallResultTool + "' access settings have not been initialized.";

        const string CallResultTool = "GetToolCallResult";

        /// <summary>
        /// What a listener-thread tool answered: the (paged) text, a tool failure, and an optional
        /// image (GetToolCallResult re-attaches the image of the call it reports, #37).
        /// </summary>
        internal readonly struct Outcome
        {
            internal readonly string Text;
            internal readonly JNode Failure;
            internal readonly byte[] ImageBytes;
            internal readonly string ImageMimeType;
            internal readonly bool FollowPending;
            internal Outcome(string text, JNode failure, byte[] imageBytes = null, string imageMimeType = null, bool followPending = false)
            {
                FollowPending = followPending;
                Text = text; Failure = failure; ImageBytes = imageBytes; ImageMimeType = imageMimeType;
            }
        }

        internal static void RefreshReaderGateOnMainThread()
        {
            string readerError = "Tool 'ReadUnityToolResultPage' is not available.";
            string scriptJobError = "Tool 'GetJobResult' is not available.";
            string callResultError = "Tool '" + CallResultTool + "' is not available.";
            try
            {
                var exposeRisk = AgentSettings.MCPServerExposeRisk;
                foreach (var info in ToolRegistry.GetAllTools())
                {
                    string name = info.method?.Name;
                    bool isReader = ToolResultRequest.IsReader(name);
                    if (!isReader && name != "GetJobResult" && name != CallResultTool) continue;
                    string error;
                    if (!AgentSettings.IsToolEnabled(name, info.isExternal))
                        error = $"Tool '{name}' is disabled in UnityAgent settings.";
                    else if ((int)info.resolvedRisk > (int)exposeRisk)
                        error = MCPRiskLimit.Rejection(name, info, exposeRisk);
                    else error = null;
                    if (isReader) readerError = error;
                    else if (name == CallResultTool) callResultError = error;
                    else scriptJobError = error;
                }
            }
            catch
            {
                readerError = "Tool 'ReadUnityToolResultPage' access settings are unavailable.";
                scriptJobError = "Tool 'GetJobResult' access settings are unavailable.";
                callResultError = "Tool '" + CallResultTool + "' access settings are unavailable.";
            }
            _readerGateError = readerError;
            _scriptJobGateError = scriptJobError;
            _callResultGateError = callResultError;
        }

        /// <summary>
        /// The work that answers this call off the main thread, or null when the call belongs on
        /// the main thread. The work may block — GetVRChatBuildTestResult, GetVRChat*UploadResult,
        /// GetJobResult and GetToolCallResult wait up to their waitSeconds, capped at 50 s so the reply beats the MCP
        /// client's ~60 s limit (#33) — so run it on a thread that is allowed to wait, never on the
        /// bridge's single reader thread.
        /// </summary>
        public static Func<string> Match(string toolName, JNode args)
        {
            var work = Match(toolName, args, out string error);
            return error == null ? work : () => error;
        }

        public static Func<string> Match(string toolName, JNode args, out string error)
            => Match(toolName, args, out error, out _, out _);

        public static Func<string> Match(string toolName, JNode args, out string error, out int errorCode, out ToolResultRequest.Options options)
        {
            var work = MatchResult(toolName, args, out error, out errorCode, out options);
            return work == null ? null : () => work().Text;
        }

        internal static Func<Outcome> MatchResult(string toolName, JNode args,
            out string error, out int errorCode, out ToolResultRequest.Options options)
        {
            errorCode = -32602;
            if (!ToolResultRequest.TryGetOptions(toolName, args, out options, out error)) return null;
            string targetName = MCPToolFailure.Target(toolName, args);
            // AnswerModalDialog never reaches the Invoker, so its target aliases (windowTitle,
            // windowTitleContains → titleContains, #36) are read here, before the unknown-key check.
            string aliasInfo = null;
            if (targetName == "AnswerModalDialog") args = NormalizeModalAliases(toolName, args, out aliasInfo);
            error = ValidateTargetArguments(toolName, args);
            if (error != null)
            {
                // Keep the Info line on errors too, so the caller sees why a key it never sent
                // (titleContains) is named — the Invoker path does the same (ArgumentNotice).
                if (aliasInfo != null) error = aliasInfo + "\n\n" + error;
                return null;
            }
            if (ToolResultRequest.IsReader(targetName) || targetName == "GetJobResult" || targetName == CallResultTool)
            {
                error = targetName == "GetJobResult" ? _scriptJobGateError
                    : targetName == CallResultTool ? _callResultGateError
                    : _readerGateError;
                if (error != null) { errorCode = -32000; return null; }
            }
            var resultOptions = options;
            if (targetName == CallResultTool && (toolName == CallResultTool || toolName == "ExecuteUnityTool"))
            {
                // Answered from the call ledger (#37) so it works while the main thread is busy with
                // the very call being asked about. Long results are paged like any other result and
                // continue with ReadUnityToolResultPage; an image result is attached again.
                JNode inner = toolName == "ExecuteUnityTool" ? args?["arguments"] : args;
                string callId = Str(inner, "callId");
                int requested = Int(inner, "waitSeconds");
                return () =>
                {
                    int wait = ClientWait.Clamp(requested, "waitSeconds",
                        "Call GetToolCallResult again to keep waiting.", out string note);
                    var answer = ToolCallLedger.Lookup(callId, wait * 1000);
                    string text = answer.Text;
                    if (note != null && callId.Trim().Length > 0) text += "\n" + note;
                    JNode failure = MCPToolFailure.FromText(targetName, text);
                    return new Outcome(failure == null ? ToolResultRequest.Format(targetName, text, resultOptions)
                        : ToolResultRequest.FormatError(targetName, text, resultOptions), failure, answer.ImageBytes, answer.ImageMimeType);
                };
            }
            bool pending = false;
            var work = MatchCore(toolName, args, 0, value => pending = value);
            return work == null ? null : () =>
            {
                string text = work();
                JNode failure = MCPToolFailure.FromText(targetName, text);
                if (aliasInfo != null) text = aliasInfo + "\n\n" + text;
                return new Outcome(failure == null ? ToolResultRequest.Format(targetName, text, resultOptions)
                    : ToolResultRequest.FormatError(targetName, text, resultOptions), failure, followPending: pending && failure == null);
            };
        }

        /// <summary>
        /// The keys each listener-thread tool reads. MatchCore reads them case-insensitively, like
        /// BindArguments binds an Invoker tool, so a case variant ("JobId") is accepted and read, two
        /// spellings of one key are rejected as ambiguous, and anything else is rejected. Must match
        /// the tool's real signature so a call is rejected here exactly when its key would be dropped.
        /// AnswerModalDialog is validated by <see cref="ValidateModalArguments"/>, which also checks
        /// value types; the reader by ToolResultRequest.TryGetOptions.
        /// </summary>
        static readonly Dictionary<string, string[]> FastArguments = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["GetEditorState"] = Array.Empty<string>(),
            ["GetUIActionResult"] = new[] { "actionId" },
            ["GetIMGUIInspectionResult"] = new[] { "inspectionId" },
            ["ListModalAutoAnswers"] = Array.Empty<string>(),
            ["GetVRChatBuildTestResult"] = new[] { "jobId", "waitSeconds" },
            ["GetVRChatAvatarUploadResult"] = new[] { "jobId", "waitSeconds" },
            ["GetVRChatWorldUploadResult"] = new[] { "jobId", "waitSeconds" },
            ["GetJobResult"] = new[] { "jobId", "waitSeconds" },
            [CallResultTool] = new[] { "callId", "waitSeconds" },
        };

        static readonly string[] ModalArguments = { "button", "titleContains", "dryRun" };

        /// <summary>
        /// A copy of the call's arguments with an unambiguous window-title alias renamed to
        /// titleContains (direct, or inside an ExecuteUnityTool envelope), or the arguments unchanged.
        /// Uses the same table and rules as the Invoker (<see cref="TargetArgumentAliases"/>).
        /// </summary>
        static JNode NormalizeModalAliases(string toolName, JNode args, out string aliasInfo)
        {
            aliasInfo = null;
            bool wrapped = toolName == "ExecuteUnityTool";
            JNode inner = wrapped ? args?["arguments"] : args;
            if (inner == null || inner.Type != JNode.JType.Object) return args;
            var rebound = TargetArgumentAliases.Rebind("ModalDialogTools", "AnswerModalDialog", ModalArguments, inner.Keys, out aliasInfo);
            if (rebound.Count == 0) return args;

            var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in rebound) renamed[pair.Value] = pair.Key;
            var copy = JNode.Obj();
            foreach (string key in inner.Keys)
                copy.AsObject[renamed.TryGetValue(key, out string parameter) ? parameter : key] = inner[key];
            if (!wrapped) return copy;

            var envelope = JNode.Obj();
            foreach (string key in args.Keys)
                envelope.AsObject[key] = key == "arguments" ? copy : args[key];
            return envelope;
        }

        /// <summary>
        /// Rejects unknown arguments of a listener-thread tool before it runs (#35), for a direct call
        /// and for one wrapped in ExecuteUnityTool (one level, like <see cref="MatchCore"/>). The
        /// envelope itself was already checked by ToolResultRequest.TryGetOptions. Targets not
        /// answered here return null and are checked by the Invoker on the main thread.
        /// </summary>
        static string ValidateTargetArguments(string toolName, JNode args)
        {
            string target = toolName;
            JNode targetArgs = args;
            if (toolName == "ExecuteUnityTool")
            {
                if (args == null) return null;
                target = args["name"].AsString ?? "";
                if (target == "ExecuteUnityTool") return null; // refused by the Invoker
                targetArgs = args["arguments"];
            }
            if (target == "AnswerModalDialog") return ValidateModalArguments(targetArgs);
            return FastArguments.TryGetValue(target, out var accepted)
                ? CheckArguments(target, targetArgs, accepted)
                : null;
        }

        /// <summary>
        /// Unknown keys (case-insensitive, as MatchCore reads them) and then case variants of one
        /// key given twice ("jobId" and "JobId"), which would otherwise be read arbitrarily.
        /// </summary>
        static string CheckArguments(string toolName, JNode args, string[] accepted)
        {
            string error = Invoker.CheckKnownArguments(toolName, args, accepted, ignoreCase: true);
            if (error != null || args == null || args.IsNull) return error;
            foreach (string key in accepted)
            {
                ToolResultRequest.ResolveKey(args, key, ignoreCase: true, out error);
                if (error != null) return error;
            }
            return null;
        }

        static string ValidateModalArguments(JNode args)
        {
            if (args == null || args.IsNull) return null;
            if (args.Type != JNode.JType.Object) return "AnswerModalDialog arguments must be an object.";
            // Case-insensitive, as MatchCore reads them: "dryrun" is read as "dryRun".
            string unknown = CheckArguments("AnswerModalDialog", args, ModalArguments);
            if (unknown != null) return unknown;
            foreach (string key in args.Keys)
            {
                JNode value = args[key];
                switch (Canonical(ModalArguments, key))
                {
                    case "button":
                    case "titleContains":
                        if (value.Type != JNode.JType.String && !value.IsNull) return $"AnswerModalDialog '{Canonical(ModalArguments, key)}' must be a string.";
                        break;
                    case "dryRun":
                        if (value.Type != JNode.JType.Bool && !(value.Type == JNode.JType.String && Tools.ToolUtility.TryParseBool(value.AsString, out _)))
                            return "AnswerModalDialog 'dryRun' must be a boolean.";
                        break;
                }
            }
            return null;
        }

        static string Canonical(string[] accepted, string key)
        {
            foreach (string name in accepted)
                if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase)) return name;
            return key;
        }

        static Func<string> MatchCore(string toolName, JNode args, int depth, Action<bool> reportPending)
        {
            if (ToolResultRequest.IsReader(toolName))
            {
                ToolResultRequest.TryReadReaderArguments(args, out string resultId, out int offset, out int limit, out int maxChars, out _);
                return () => ToolResultPager.ReadPage(resultId, offset, limit, maxChars);
            }
            switch (toolName)
            {
                // MCP clients on the 4-tool surface never call a Unity tool by name — they call
                // ExecuteUnityTool(name=..., arguments=...). Seen from here that is tool
                // "ExecuteUnityTool", so without this unwrap the fast-path only ever matched a
                // client that addressed GetEditorState directly, and a wrapped call fell through
                // to the stall check and was rejected as "main thread blocked" — exactly when
                // these tools are needed. One level only: ExecuteUnityTool nested in itself is
                // refused by the Invoker anyway.
                case "ExecuteUnityTool":
                    if (depth > 0 || args == null) return null;
                    return MatchCore(args["name"].AsString ?? "", args["arguments"], depth + 1, reportPending);

                case "GetEditorState":
                    return Tools.EditorStateTools.GetEditorState;

                // These read locked caches only. An action's callback can hold the main thread
                // in a modal, so its status must not wait behind the callback it describes.
                case "GetUIActionResult":
                    return () => Tools.UIActionTools.GetUIActionResult(Str(args, "actionId"));

                case "GetIMGUIInspectionResult":
                    return () => Tools.IMGUIInspectionTools.GetIMGUIInspectionResult(Str(args, "inspectionId"));

                case "AnswerModalDialog":
                {
                    string button = Str(args, "button");
                    string titleContains = Str(args, "titleContains");
                    bool dryRun = Flag(args, "dryRun");
                    return () => Tools.ModalDialogTools.AnswerModalDialog(button, titleContains, dryRun);
                }

                // Read-only view of the auto-answer rules; useful while a dialog is up to see
                // why (or why not) it was answered. Set/Clear stay on the main thread — they are
                // for arming before the run, and they write to the store.
                case "ListModalAutoAnswers":
                    return Tools.ModalDialogTools.ListModalAutoAnswers;

                // Polled while the SDK build holds the main thread (#29). Never returns null: an id
                // that is not in memory (domain reload, typo) is answered from the in-memory mirror
                // of the session records, so it cannot end up queued behind the build.
                case "GetVRChatBuildTestResult":
                    return Tools.VRChatBuildTestTools.MatchOffMainThread(Str(args, "jobId"), Int(args, "waitSeconds"));

                // Same for an UploadVRChatAvatar / UploadVRChatWorld job (#33): the SDK build holds the
                // main thread for most of the upload, and this is the only way to learn how it ended.
                case "GetVRChatAvatarUploadResult":
                    return Tools.VRChatUploadTools.MatchAvatarUploadOffMainThread(Str(args, "jobId"), Int(args, "waitSeconds"));

                case "GetVRChatWorldUploadResult":
                    return Tools.VRChatUploadTools.MatchWorldUploadOffMainThread(Str(args, "jobId"), Int(args, "waitSeconds"));

                case "GetJobResult":
                    return Tools.ScriptJobTools.MatchOffMainThread(Str(args, "jobId"), Int(args, "waitSeconds"), reportPending);

                default:
                    return null;
            }
        }

        /// <summary>
        /// The value of <paramref name="key"/>, matched case-insensitively like BindArguments. Two
        /// spellings of one key were already rejected by ValidateTargetArguments; if one slips
        /// through anyway, the key reads as absent.
        /// </summary>
        static JNode Arg(JNode args, string key)
        {
            string resolved = ToolResultRequest.ResolveKey(args, key, ignoreCase: true, out string error);
            return error != null || resolved == null ? JNode.NullNode : args[resolved];
        }

        static string Str(JNode args, string key)
            => Arg(args, key).AsString ?? "";

        /// <summary>
        /// Accepts a JSON bool or the strings ToolUtility.TryParseBool understands, since not
        /// every MCP client types its arguments.
        /// </summary>
        static bool Flag(JNode args, string key)
        {
            var node = Arg(args, key);
            if (node.Type == JNode.JType.Bool) return node.AsBool;
            if (node.Type == JNode.JType.String) return Tools.ToolUtility.TryParseBool(node.AsString, out bool b) && b;
            return false;
        }

        /// <summary>A JSON number or a numeric string; anything else is 0.</summary>
        static int Int(JNode args, string key)
        {
            var node = Arg(args, key);
            if (node.Type == JNode.JType.Number) return node.AsInt;
            if (node.Type == JNode.JType.String && int.TryParse(node.AsString, out int n)) return n;
            return 0;
        }
    }
}
