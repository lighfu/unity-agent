using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using AjisaiFlow.UnityAgent.SDK;
using UnityEditor;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// `tools/call` の本体。メインスレッドから実行される。
    /// 同期ツールは即実行して <see cref="PendingCall.SetResult"/>。
    /// <see cref="IEnumerator"/> を返す非同期ツールはエディタコルーチンで駆動し、
    /// 最後に yield された文字列を結果とする (UnityAgentCore.ExecuteToolsAsync と同じ挙動)。
    /// </summary>
    internal static class Invoker
    {
        public static void Invoke(PendingCall call)
        {
            if (string.IsNullOrEmpty(call.ToolName))
            {
                call.SetError("Tool name is required.", null, -32602);
                return;
            }

            string pagingError = call.ConfigureResultPaging();
            if (pagingError != null)
            {
                call.SetError(pagingError, null, -32602);
                return;
            }

            // ── Meta-tools (SearchUnityTool / DescribeUnityTool / ExecuteUnityTool) ──
            if (TryInvokeMetaTool(call)) return;

            // ExecuteUnityTool の外側のキーは ConfigureResultPaging (ToolResultRequest.TryGetOptions) が
            // 対象の Risk に依らず検査済み。ここまで来た envelope は name / arguments / result* だけ。
            if (call.ToolName == "ExecuteUnityTool")
            {
                string targetName = call.Arguments["name"].AsString ?? "";
                if (string.IsNullOrEmpty(targetName))
                {
                    AgentLogger.Warning(LogTag.MCP, "ExecuteUnityTool called without 'name' argument.");
                    call.SetError("ExecuteUnityTool: 'name' is required.", null, -32602);
                    return;
                }
                if (targetName == "ExecuteUnityTool")
                {
                    // 再入は深さ 1 で打ち切る。通せば name をどこまでも入れ子にできてしまう
                    AgentLogger.Warning(LogTag.MCP, "ExecuteUnityTool called with name='ExecuteUnityTool' (nesting refused).");
                    call.SetError("ExecuteUnityTool cannot invoke itself.",
                        "Pass the Unity tool's own name as 'name' — e.g. ExecuteUnityTool(name=\"ListRootObjects\", arguments={}).",
                        -32602);
                    return;
                }
                JNode targetArgs = call.Arguments["arguments"];
                if (targetArgs != null && !targetArgs.IsNull && targetArgs.Type != JNode.JType.Object)
                {
                    call.SetError("ExecuteUnityTool: 'arguments' must be an object.", null, -32602);
                    return;
                }
                if (targetArgs == null || targetArgs.IsNull)
                    targetArgs = JNode.Obj();

                AgentLogger.Debug(LogTag.MCP, $"meta ExecuteUnityTool → rewrite target={targetName} argsBytes={targetArgs.ToJson().Length}");
                // 元の call を rewrite して通常のディスパッチパスに再入
                call.Rewrite(targetName, targetArgs);

                // rewrite 後にもう一度だけメタツールを見る (#25)。DescribeUnityTool の出力は
                // 毎回 "Usage: ExecuteUnityTool(name=...)" で締まるので、呼び出し側は
                // 「Unity 側の道具は全部 ExecuteUnityTool 経由」と学習し、検索までその経路に
                // 載せてくる。ここで拾わないと FindTool に落ちて "not found" になり、似た名前の
                // Unity ツールも無いので "Did you mean" すら出ない。
                if (TryInvokeMetaTool(call)) return;
                // fall through to normal dispatch (GetUnityAgentInfo は通常ツールとして登録
                // されているので、ここから FindTool で普通に見つかる)
            }

            InvokeRegistered(call);
        }

        static void InvokeRegistered(PendingCall call, bool batchItem = false)
        {
            var toolInfo = FindTool(call.ToolName);
            if (toolInfo == null)
            {
                var suggestions = SuggestSimilar(call.ToolName);
                string detail = suggestions.Count > 0
                    ? $"Did you mean: {string.Join(", ", suggestions)}"
                    : "No matching tool.";
                AgentLogger.Warning(LogTag.MCP, $"Tool not found: '{call.ToolName}'. {detail}");
                call.SetError(ToolNotFoundMessage(call.ToolName, suggestions), detail, -32601);
                return;
            }

            var info = toolInfo.Value;
            var method = info.method;

            if (batchItem && !CanBatch(info))
            {
                call.SetError($"Tool '{method.Name}' is not an approved read-only batch tool.", null, -32602);
                return;
            }

            // 有効化 + リスクゲート (tools/list と同じ判定を再適用)
            if (!AgentSettings.IsToolEnabled(method.Name, info.isExternal))
            {
                AgentLogger.Warning(LogTag.MCP, $"Tool '{method.Name}' rejected: disabled in UnityAgent settings.");
                call.SetError($"Tool '{method.Name}' is disabled in UnityAgent settings.", null, -32000);
                return;
            }
            var exposeRisk = AgentSettings.MCPServerExposeRisk;
            if ((int)info.resolvedRisk > (int)exposeRisk)
            {
                AgentLogger.Warning(LogTag.MCP,
                    $"Tool '{method.Name}' rejected: risk {info.resolvedRisk} ({MCPRiskLimit.Reason(info)}) > expose limit {exposeRisk}.");
                call.SetError(MCPRiskLimit.Rejection(method.Name, info, exposeRisk), null, -32000);
                return;
            }

            // 引数バインド。知らない引数は Risk に依らず実行前に拒否する (#35)。
            // 読み取り系でも、対象を選ぶ引数が捨てられると別のものの結果が返り、
            // 呼び出し側はそれを前提に次の変更を組み立ててしまう。
            // 対象を指す引数の別名 (goName → gameObjectName 等, #36) は未知の判定より先に読み替え、
            // 読み替えた旨は結果 (エラーでも) の先頭に Info 行で返す。
            object[] typedArgs;
            string bindError = BindArguments(method, call.Arguments, out typedArgs, out string aliasNotice);
            if (aliasNotice != null)
            {
                call.ArgumentNotice = aliasNotice;
                AgentLogger.Debug(LogTag.MCP, $"alias tool={method.Name}: {aliasNotice.Replace("\n", " ")}");
            }
            if (bindError != null)
            {
                AgentLogger.Warning(LogTag.MCP, $"Bind error tool={method.Name}: {bindError}");
                call.SetError(bindError, null, -32602);
                return;
            }

            // 実行
            int groupBefore = Undo.GetCurrentGroup();
            object rawResult;
            string argsJson = call.Arguments.ToJson();
            var invokeSw = Stopwatch.StartNew();
            try
            {
                // ルーチン呼び出し単位は Debug。WAITING_USER_CHOICE や FAIL は上位レベルで残る。
                AgentLogger.Debug(LogTag.MCP,
                    $"invoke START tool={method.Name} risk={info.resolvedRisk} external={info.isExternal} params={method.GetParameters().Length} argsBytes={argsJson.Length} args={Truncate(argsJson, 400)}");
                AgentLogger.Info(LogTag.MCP, $"Executing: {method.Name}");
                var previous = _currentCall;
                _currentCall = call.Record;
                try { rawResult = method.Invoke(null, typedArgs); }
                finally { _currentCall = previous; }
            }
            catch (TargetInvocationException tex)
            {
                invokeSw.Stop();
                var inner = tex.InnerException ?? tex;
                string data = DeveloperMode.IsDevBuild ? inner.ToString() : null;
                AgentLogger.Warning(LogTag.MCP, $"invoke FAIL tool={method.Name} elapsed={invokeSw.ElapsedMilliseconds}ms ex={inner.GetType().Name}: {inner.Message}");
                call.SetError($"Error executing tool {method.Name}: {inner.Message}", data, executionFailure: true);
                return;
            }
            catch (Exception ex)
            {
                invokeSw.Stop();
                string data = DeveloperMode.IsDevBuild ? ex.ToString() : null;
                AgentLogger.Warning(LogTag.MCP, $"invoke FAIL tool={method.Name} elapsed={invokeSw.ElapsedMilliseconds}ms ex={ex.GetType().Name}: {ex.Message}");
                call.SetError($"Error executing tool {method.Name}: {ex.Message}", data, executionFailure: true);
                return;
            }

            if (rawResult is IEnumerator enumerator)
            {
                AgentLogger.Debug(LogTag.MCP, $"invoke async tool={method.Name} (IEnumerator coroutine path, sync elapsed={invokeSw.ElapsedMilliseconds}ms)");
                // コルーチンを起動し、完了時に結果を回収
                EditorCoroutineUtility.StartCoroutineOwnerless(RunAsyncTool(method.Name, enumerator, call, groupBefore, invokeSw));
                return;
            }
            invokeSw.Stop();

            // 同期結果
            string resStr = rawResult?.ToString() ?? "Success (No return value)";

            // AskUser 等のユーザー対話ツールが sentinel を返した場合は UI 側で選択を待つ
            if (batchItem)
            {
                // Only synchronous text queries are allowed. Do not consume another
                // tool's pending image or enter the user-choice path for a query.
                call.SetResult(resStr);
                return;
            }
            if (resStr == "__WAITING_USER_CHOICE__")
            {
                AgentLogger.Info(LogTag.MCP, $"invoke WAITING_USER_CHOICE tool={method.Name} question=\"{Truncate(UserChoiceState.Question ?? "", 80)}\"");
                AgentMCPServer.TraceLog($"  WaitForUserChoice start: tool={method.Name}, pending={UserChoiceState.IsPending}, question={UserChoiceState.Question}");
                AgentMCPServer.RaiseUserChoiceRequested();
                EditorCoroutineUtility.StartCoroutineOwnerless(WaitForUserChoice(call));
                return;
            }

            CaptureAndClearPendingImage(call);
            AgentLogger.Debug(LogTag.MCP,
                $"invoke OK tool={method.Name} elapsed={invokeSw.ElapsedMilliseconds}ms textBytes={resStr.Length} imgBytes={(call.ImageBytes?.Length ?? 0)}");
            call.SetResult(resStr);
        }

        static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= max) return s;
            return s.Substring(0, max) + "…";
        }

        /// <summary>
        /// Capture-style tools (CaptureSceneView / CaptureExpressionPreview / CaptureMultiAngle)
        /// stash the PNG on <see cref="Tools.SceneViewTools.PendingImageBytes"/> so the in-editor
        /// chat can inline it into the next user turn. For MCP callers the bytes must be pulled
        /// off the static slot and attached to this specific call's result, otherwise the
        /// remote LLM only ever sees the tool's summary string ("Success: Captured ...") and
        /// silently misses the actual image.
        /// </summary>
        static void CaptureAndClearPendingImage(PendingCall call)
        {
            var bytes = Tools.SceneViewTools.PendingImageBytes;
            if (bytes == null || bytes.Length == 0) return;
            call.SetImage(bytes, Tools.SceneViewTools.PendingImageMimeType);
            Tools.SceneViewTools.ClearPendingImage();
        }

        /// <summary>
        /// AskUser 等でユーザー選択待ちになった場合、<see cref="UserChoiceState"/> が解決するまで
        /// コルーチンでポーリングし、確定したら MCP 呼び出しに結果を返却する。
        /// </summary>
        static IEnumerator WaitForUserChoice(PendingCall call)
        {
            var waitSw = Stopwatch.StartNew();
            while (UserChoiceState.SelectedIndex < 0)
            {
                // A caller that timed out or went away no longer gets the answer, so stop asking the
                // user (as before #37). A detached caller polls GetToolCallResult and keeps waiting.
                if (call.Cancelled || call.CallerTimedOut)
                {
                    waitSw.Stop();
                    AgentLogger.Info(LogTag.MCP, $"invoke USER_CHOICE CANCELLED tool={call.ToolName} waited={waitSw.ElapsedMilliseconds}ms");
                    UserChoiceState.Clear();
                    call.SetError("User choice cancelled.", null, -32000);
                    yield break;
                }
                yield return null;
            }

            waitSw.Stop();
            int idx = UserChoiceState.SelectedIndex;
            bool isCustomText = UserChoiceState.CustomText != null;
            string selected = UserChoiceState.CustomText
                ?? UserChoiceState.Options?[idx]
                ?? "";
            string resultText = isCustomText
                ? $"User responded: \"{selected}\""
                : $"User selected: \"{selected}\"";
            AgentLogger.Info(LogTag.MCP,
                $"invoke USER_CHOICE RESOLVED tool={call.ToolName} waited={waitSw.ElapsedMilliseconds}ms kind={(isCustomText ? "custom-text" : "option-index")} index={idx} textLen={selected.Length}");
            UserChoiceState.Clear();
            call.SetResult(resultText);
        }

        // Scope the record to one invocation or MoveNext, never across a yield. Other tools can run between
        // editor ticks, and a nested editor update must restore its caller's record.
        [ThreadStatic] static ToolCallLedger.Record _currentCall;
        internal static ToolCallLedger.Record CurrentCall => _currentCall;

        static IEnumerator RunAsyncTool(string toolName, IEnumerator inner, PendingCall call, int groupBefore, Stopwatch sw)
        {
            string asyncResult = null;
            int steps = 0;
            while (true)
            {
                bool hasMore;
                try
                {
                    var previous = _currentCall;
                    _currentCall = call.Record;
                    try { hasMore = inner.MoveNext(); }
                    finally { _currentCall = previous; }
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    string data = DeveloperMode.IsDevBuild ? ex.ToString() : null;
                    AgentLogger.Warning(LogTag.MCP, $"invoke FAIL async tool={toolName} steps={steps} elapsed={sw.ElapsedMilliseconds}ms ex={ex.GetType().Name}: {ex.Message}");
                    call.SetError($"Error during async tool {toolName}: {ex.Message}", data, executionFailure: true);
                    yield break;
                }
                if (!hasMore) break;
                if (inner.Current is string s) asyncResult = s;
                steps++;
                yield return inner.Current;
            }

            sw.Stop();
            CaptureAndClearPendingImage(call);
            string resText = asyncResult ?? "Success (No return value)";
            AgentLogger.Debug(LogTag.MCP,
                $"invoke OK async tool={toolName} steps={steps} elapsed={sw.ElapsedMilliseconds}ms textBytes={resText.Length} imgBytes={(call.ImageBytes?.Length ?? 0)}");
            call.SetResult(resText);
        }

        // ─── Argument binding ───

        /// <summary>
        /// Bind arguments before any tool code can run. Unknown keys, non-object arguments and two
        /// spellings of one parameter are rejected for every tool regardless of its Risk (#35).
        /// Case variants and <see cref="TargetArgumentAliases.LegacyAlias(MethodInfo, string)"/> names
        /// stay accepted. Before the unknown check, an unambiguous target alias (goName for
        /// gameObjectName, windowTitle for titleContains, ...) is read as the tool's target parameter
        /// (#36); <paramref name="aliasNotice"/> then carries the "Info: ..." lines, also on error.
        /// </summary>
        internal static string BindArguments(MethodInfo method, JNode args, out object[] typedArgs, out string aliasNotice)
        {
            var parameters = method.GetParameters();
            typedArgs = new object[parameters.Length];
            aliasNotice = null;
            if (args != null && !args.IsNull && args.Type != JNode.JType.Object)
                return $"Arguments for {method.Name} must be an object.";
            var rebound = args != null && args.Type == JNode.JType.Object
                ? TargetArgumentAliases.Rebind(method, parameters, args.Keys, out aliasNotice)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            string unknown = DescribeUnknownArguments(method, parameters, args, rebound);
            if (unknown != null) return unknown;

            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                // A rebound key matches no parameter, so it cannot conflict with ResolveArgKey's match:
                // rebinding happens only when nothing was supplied for the target itself.
                string conflict = null;
                string key = rebound.TryGetValue(p.Name, out string reboundKey)
                    ? reboundKey
                    : ResolveArgKey(args, p.Name, TargetArgumentAliases.LegacyAlias(method, p.Name), out conflict);
                if (conflict != null) return conflict;
                JNode raw = key != null ? args[key] : JNode.NullNode;

                if (raw.IsNull)
                {
                    if (p.HasDefaultValue)
                    {
                        typedArgs[i] = p.DefaultValue;
                        continue;
                    }
                    return $"Missing required argument '{p.Name}' for {method.Name}.";
                }

                object converted;
                try
                {
                    converted = ConvertJsonToParam(raw, p.ParameterType);
                }
                catch (Exception ex)
                {
                    return $"Cannot convert argument '{p.Name}' to {p.ParameterType.Name}: {ex.Message}";
                }

                if (converted is string sv && AllowEmptyStringAttribute.RejectsValue(p, sv))
                {
                    return $"Required parameter '{p.Name}' cannot be empty.";
                }

                typedArgs[i] = converted;
            }

            return null;
        }

        static string ResolveArgKey(JNode args, string paramName, string alias, out string conflict)
        {
            conflict = null;
            if (args == null || paramName == null) return null;

            string found = null;
            foreach (var key in args.Keys)
            {
                if (!MatchesArgument(key, paramName, alias)) continue;
                if (found != null)
                {
                    conflict = $"Arguments '{ToolResultRequest.PreviewKey(found)}' and '{ToolResultRequest.PreviewKey(key)}' refer to the same parameter. Pass '{paramName}' once.";
                    return null;
                }
                found = key;
            }
            return found;
        }

        static bool MatchesArgument(string key, string parameter, string alias) =>
            string.Equals(key, parameter, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key, alias, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Rejects keys that match no parameter (by name or legacy alias) and were not rebound by
        /// <see cref="TargetArgumentAliases.Rebind(MethodInfo, ParameterInfo[], IEnumerable{string}, out string)"/>.
        /// A target-family key that could not be rebound (two aliases at once, or the target was also
        /// given) is hinted at the tool's single target of that family.
        /// </summary>
        static string DescribeUnknownArguments(MethodInfo method, ParameterInfo[] parameters, JNode args, Dictionary<string, string> rebound)
        {
            if (args == null || args.Type != JNode.JType.Object) return null;

            var unknown = new List<string>();
            foreach (var key in args.Keys)
            {
                if (rebound != null && rebound.ContainsValue(key)) continue;
                bool known = false;
                for (int i = 0; i < parameters.Length; i++)
                {
                    if (MatchesArgument(key, parameters[i].Name, TargetArgumentAliases.LegacyAlias(method, parameters[i].Name)))
                    {
                        known = true;
                        break;
                    }
                }
                if (!known) unknown.Add(key);
            }
            if (unknown.Count == 0) return null;
            return DescribeUnknownArguments(method.Name, unknown, parameters.Select(p => p.Name).ToArray(),
                key => TargetArgumentAliases.SoleTarget(method, parameters, key));
        }

        // ─── Unknown-argument messages (shared by every MCP path, #35) ───
        // Invoker (all Risk levels), meta tools, the ExecuteUnityTool envelope and the listener-thread
        // tools all build their rejection here so a caller sees one shape: the unknown key, a
        // did-you-mean, and the accepted list. Pure string work: safe on listener threads.

        /// <summary>How many unknown keys a rejection lists before summarising the rest.</summary>
        const int MaxListedUnknownArguments = 5;

        /// <summary>
        /// "{tool} received an unknown argument 'k' (did you mean 's'?). Accepted: a, b."
        /// Keys are shortened with <see cref="ToolResultRequest.PreviewKey"/> and at most
        /// <see cref="MaxListedUnknownArguments"/> are listed, so a hostile key set cannot grow the message.
        /// </summary>
        /// <param name="suggest">
        /// Optional hint tried before <see cref="SuggestArgument"/> (the Invoker passes the tool's single
        /// target parameter of the key's alias family, #36). Null or a null result falls back.
        /// </param>
        internal static string DescribeUnknownArguments(string toolName, IReadOnlyList<string> unknownKeys, IReadOnlyList<string> accepted,
            Func<string, string> suggest = null)
        {
            accepted ??= Array.Empty<string>();
            int count = unknownKeys?.Count ?? 0;
            var sb = new System.Text.StringBuilder();
            sb.Append(toolName).Append(count == 1 ? " received an unknown argument " : " received unknown arguments ");
            int listed = Math.Min(count, MaxListedUnknownArguments);
            for (int i = 0; i < listed; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append('\'').Append(ToolResultRequest.PreviewKey(unknownKeys[i])).Append('\'');
                string hint = suggest?.Invoke(unknownKeys[i]) ?? SuggestArgument(accepted, unknownKeys[i]);
                if (hint != null) sb.Append(" (did you mean '").Append(hint).Append("'?)");
            }
            if (count > listed) sb.Append(", and ").Append(count - listed).Append(" more");
            sb.Append('.');

            sb.Append(accepted.Count == 0
                ? " This tool takes no arguments."
                : " Accepted: " + string.Join(", ", accepted) + ".");
            return sb.ToString();
        }

        /// <summary>
        /// Rejects keys outside <paramref name="accepted"/> (null when every key is accepted, or when
        /// <paramref name="args"/> is absent / JSON null). <paramref name="ignoreCase"/> must match how
        /// the path actually reads its keys, so a key is accepted only if it would be read.
        /// </summary>
        internal static string CheckKnownArguments(string toolName, JNode args, IReadOnlyList<string> accepted, bool ignoreCase, string suffix = null)
        {
            if (args == null || args.IsNull) return null;
            if (args.Type != JNode.JType.Object) return $"{toolName} arguments must be an object.";
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            List<string> unknown = null;
            foreach (string key in args.Keys)
            {
                bool known = false;
                for (int i = 0; i < accepted.Count; i++)
                {
                    if (string.Equals(key, accepted[i], comparison)) { known = true; break; }
                }
                if (!known) (unknown ??= new List<string>()).Add(key);
            }
            return unknown == null ? null : DescribeUnknownArguments(toolName, unknown, accepted) + suffix;
        }

        /// <summary>
        /// The accepted name closest to an unknown key, or null. First a case-insensitive substring
        /// match either way (covers case variants and truncations such as 'offs'); then a small
        /// edit distance (typos such as 'limt'); then the most shared camelCase words of 3+ chars
        /// ('windowTitle' → 'titleContains', 'gameObjectName' → 'goName'). Ties keep the first.
        /// </summary>
        internal static string SuggestArgument(IReadOnlyList<string> accepted, string key)
        {
            if (string.IsNullOrEmpty(key) || accepted == null || accepted.Count == 0) return null;
            foreach (string name in accepted)
            {
                if (string.IsNullOrEmpty(name)) continue;
                if (name.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0
                    || key.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                    return name;
            }

            // Only short keys are worth a typo check; also keeps the cost bounded for absurd keys.
            if (key.Length <= 64)
            {
                string closest = null;
                int best = int.MaxValue;
                foreach (string name in accepted)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    int allowed = Math.Min(2, Math.Max(1, Math.Min(key.Length, name.Length) / 3));
                    int distance = EditDistance(key, name, allowed);
                    if (distance <= allowed && distance < best) { best = distance; closest = name; }
                }
                if (closest != null) return closest;
            }

            var keyWords = CamelWords(key);
            if (keyWords.Count == 0) return null;
            string overlap = null;
            int most = 0;
            foreach (string name in accepted)
            {
                if (string.IsNullOrEmpty(name)) continue;
                int shared = 0;
                foreach (string word in CamelWords(name))
                    if (keyWords.Contains(word)) shared++;
                if (shared > most) { most = shared; overlap = name; }
            }
            return overlap;
        }

        /// <summary>Case-insensitive Levenshtein distance; returns limit + 1 once it is clearly exceeded.</summary>
        static int EditDistance(string a, string b, int limit)
        {
            if (Math.Abs(a.Length - b.Length) > limit) return limit + 1;
            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) previous[j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                current[0] = i;
                int rowMin = current[0];
                char ca = char.ToLowerInvariant(a[i - 1]);
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = ca == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                    current[j] = Math.Min(Math.Min(previous[j] + 1, current[j - 1] + 1), previous[j - 1] + cost);
                    if (current[j] < rowMin) rowMin = current[j];
                }
                if (rowMin > limit) return limit + 1;
                var swap = previous; previous = current; current = swap;
            }
            return previous[b.Length];
        }

        /// <summary>Lower-cased camelCase / snake_case words of 3 or more chars ("gameObjectName" → game, object, name).</summary>
        static HashSet<string> CamelWords(string s)
        {
            var words = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(s) || s.Length > 256) return words;
            int start = -1;
            for (int i = 0; i <= s.Length; i++)
            {
                bool boundary = i == s.Length || !char.IsLetterOrDigit(s[i]);
                if (!boundary && start >= 0 && char.IsUpper(s[i])
                    && (char.IsLower(s[i - 1]) || char.IsDigit(s[i - 1])
                        || (i + 1 < s.Length && char.IsUpper(s[i - 1]) && char.IsLower(s[i + 1]))))
                {
                    if (i - start >= 3) words.Add(s.Substring(start, i - start).ToLowerInvariant());
                    start = i;
                    continue;
                }
                if (boundary)
                {
                    if (start >= 0 && i - start >= 3) words.Add(s.Substring(start, i - start).ToLowerInvariant());
                    start = -1;
                }
                else if (start < 0) start = i;
            }
            return words;
        }

        static object ConvertJsonToParam(JNode node, Type targetType)
        {
            if (targetType == typeof(string))
            {
                switch (node.Type)
                {
                    case JNode.JType.String: return node.AsString;
                    case JNode.JType.Number: return node.AsNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    case JNode.JType.Bool: return node.AsBool ? "true" : "false";
                    case JNode.JType.Array:
                    case JNode.JType.Object:
                        return node.ToJson();
                    default: return "";
                }
            }
            if (targetType == typeof(int)) return (int)GetNumber(node);
            if (targetType == typeof(long)) return (long)GetNumber(node);
            if (targetType == typeof(short)) return (short)GetNumber(node);
            if (targetType == typeof(byte)) return (byte)GetNumber(node);
            if (targetType == typeof(float)) return (float)GetNumber(node);
            if (targetType == typeof(double)) return GetNumber(node);
            if (targetType == typeof(decimal)) return (decimal)GetNumber(node);
            if (targetType == typeof(bool))
            {
                if (node.Type == JNode.JType.Bool) return node.AsBool;
                if (node.Type == JNode.JType.String)
                    return bool.Parse(node.AsString);
                if (node.Type == JNode.JType.Number) return node.AsNumber != 0;
                throw new FormatException("Expected boolean.");
            }

            // Fallback: try Convert.ChangeType through string representation
            string asString = node.Type == JNode.JType.String
                ? node.AsString
                : node.ToJson();
            return Convert.ChangeType(asString, targetType, System.Globalization.CultureInfo.InvariantCulture);
        }

        static double GetNumber(JNode node)
        {
            if (node.Type == JNode.JType.Number) return node.AsNumber;
            if (node.Type == JNode.JType.String)
            {
                if (double.TryParse(node.AsString,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out double d))
                    return d;
            }
            if (node.Type == JNode.JType.Bool) return node.AsBool ? 1 : 0;
            throw new FormatException("Expected numeric value.");
        }

        // ─── Meta-tools ───

        /// <summary>
        /// SearchUnityTool / DescribeUnityTool を name で判定して実行する。該当しなければ false。
        /// トップレベルの呼び出しと、ExecuteUnityTool が rewrite した後の両方から呼ばれる。
        /// ExecuteUnityTool 自体はここでは扱わない (rewrite の前に Invoke 側で処理する)。
        /// </summary>
        static readonly string[] SearchToolArguments = { "query", "limit", "offset", "format" };
        static readonly string[] DescribeToolArguments = { "name" };

        // Risk alone is not a read-only guarantee (e.g. SelectGameObject changes Selection).
        // Bind the allowlist to the actual built-in type, not a matching SDK method name.
        internal const int MaxBatchCalls = 8;
        static readonly Dictionary<string, string> BatchTools = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GetEditorState"] = "EditorStateTools",
            ["GetPlayModeState"] = "EditorStateTools",
            ["GetSceneInfo"] = "SceneManagementTools",
            ["ListLoadedScenes"] = "SceneManagementTools",
            ["GetConsoleLogs"] = "ConsoleTools",
            ["ListRootObjects"] = "HierarchyTools",
            ["ListChildren"] = "HierarchyTools",
            ["GetHierarchyTree"] = "HierarchyTools",
            ["FindObjectsByName"] = "HierarchyTools",
            ["FindObjectsByComponent"] = "HierarchyTools",
            ["GetTransformPath"] = "HierarchyTools",
            ["GetTransform"] = "SceneTools",
            ["InspectGameObject"] = "InspectorTools",
            ["GetComponentProperties"] = "PropertyTools",
            ["GetProperty"] = "PropertyTools",
        };

        internal static IEnumerable<string> BatchNames => BatchTools.Keys;

        internal static bool CanBatch(ToolRegistry.ToolInfo info)
        {
            var method = info.method;
            var type = method.DeclaringType;
            return !info.isExternal && info.resolvedRisk == ToolRisk.Safe && method.ReturnType == typeof(string)
                && type?.Assembly == typeof(Invoker).Assembly && type.Namespace == "AjisaiFlow.UnityAgent.Editor.Tools"
                && BatchTools.TryGetValue(method.Name, out string owner) && type.Name == owner;
        }

        static readonly string[] BatchKeys = { "calls" };
        static readonly string[] BatchItemKeys = { "name", "arguments" };

        static void InvokeBatch(PendingCall call)
        {
            var args = call.Arguments;
            var calls = args["calls"];
            string error = CheckKnownArguments("ExecuteUnityBatch", args, BatchKeys, ignoreCase: false);
            if (error != null || calls.Type != JNode.JType.Array || calls.Count < 1 || calls.Count > MaxBatchCalls)
            {
                call.SetError(error ?? $"ExecuteUnityBatch requires an array of 1 to {MaxBatchCalls} calls.", null, -32602);
                return;
            }

            var results = JNode.Arr();
            int succeeded = 0;
            foreach (var item in calls.AsArray)
            {
                var output = InvokeBatchItem(item, results.Count);
                if (output["ok"].AsBool) succeeded++;
                results.AsArray.Add(output);
            }
            call.SetResult(JNode.Obj(("succeeded", JNode.Num(succeeded)),
                ("failed", JNode.Num(calls.Count - succeeded)), ("results", results)).ToJson());
        }

        static JNode InvokeBatchItem(JNode item, int index)
        {
            bool isObject = item.Type == JNode.JType.Object;
            string name = isObject && item["name"].Type == JNode.JType.String ? item["name"].AsString : "";
            var result = JNode.Obj(("index", JNode.Num(index)), ("name", JNode.Str(ToolResultRequest.PreviewKey(name))));
            JNode Failed(int code, string reason)
            {
                result.AsObject.Add("ok", JNode.Bool(false));
                result.AsObject.Add("error", JNode.Obj(("code", JNode.Num(code)), ("message", JNode.Str(reason))));
                return result;
            }
            if (string.IsNullOrWhiteSpace(name) || name.Length > 96)
                return Failed(-32602, "Each call must have a valid tool name.");
            string error = CheckKnownArguments("ExecuteUnityBatch item", item, BatchItemKeys, ignoreCase: false);
            if (error != null) return Failed(-32602, error);
            if (item.Has("arguments") && item["arguments"].Type != JNode.JType.Object)
                return Failed(-32602, "Each call's arguments must be an object.");

            // Deliberately skip meta dispatch. Every item still goes through the normal
            // enabled/risk checks, argument binding and tool error handling.
            var child = new PendingCall(name, item.Has("arguments") ? item["arguments"] : JNode.Obj());
            child.MarkExecutionStart();
            InvokeRegistered(child, batchItem: true);
            if (child.Error != null || child.ToolFailure != null)
                return Failed(child.ErrorCode, child.Error ?? child.ResultText);
            result.AsObject.Add("ok", JNode.Bool(true));
            if (ToolResultPager.IsSavedPage(child.ResultText))
                result.AsObject.Add("snapshot", JNode.Parse(child.ResultText));
            else
                result.AsObject.Add("text", JNode.Str(child.ResultText));
            return result;
        }

        static bool TryInvokeMetaTool(PendingCall call)
        {
            if (call.ToolName == "ExecuteUnityBatch")
            {
                InvokeBatch(call);
                return true;
            }
            // Meta tools read their keys case-insensitively, like ordinary tools bound by
            // BindArguments, so case variants are accepted and anything else is rejected (#35).
            if (call.ToolName == "SearchUnityTool")
            {
                string searchError = Invoker.CheckKnownArguments("SearchUnityTool", call.Arguments, SearchToolArguments, ignoreCase: true);
                string queryKey = searchError == null ? ToolResultRequest.ResolveKey(call.Arguments, "query", true, out searchError) : null;
                string formatKey = searchError == null ? ToolResultRequest.ResolveKey(call.Arguments, "format", true, out searchError) : null;
                string format = formatKey == null ? "text" : call.Arguments[formatKey].AsString;
                if (searchError == null && format != "text" && format != "json")
                    searchError = "Error: SearchUnityTool format must be 'text' or 'json'.";
                int limit = 20, offset = 0;
                if (searchError != null
                    || !ToolResultRequest.ReadInteger(call.Arguments, "limit", 20, out limit, out searchError, ignoreCase: true)
                    || !ToolResultRequest.ReadInteger(call.Arguments, "offset", 0, out offset, out searchError, ignoreCase: true))
                {
                    call.SetError(searchError, null, -32602);
                    return true;
                }
                string query = (queryKey != null ? call.Arguments[queryKey].AsString : null) ?? "";
                if (offset < 0 || limit < 1 || limit > ToolResultPager.MaximumLimit)
                {
                    call.SetError("Error: SearchUnityTool offset must be non-negative and limit must be between 1 and 200.", null, -32602);
                    return true;
                }
                var sw = Stopwatch.StartNew();
                AgentLogger.Info(LogTag.MCP, $"Executing: {call.ToolName}");
                string res = Handlers.ImplSearchTool(query, limit, offset, format == "json");
                sw.Stop();
                AgentLogger.Debug(LogTag.MCP, $"meta SearchUnityTool query=\"{Truncate(query, 80)}\" limit={limit} textBytes={res.Length} elapsed={sw.ElapsedMilliseconds}ms");
                call.SetResult(res);
                return true;
            }
            if (call.ToolName == "DescribeUnityTool")
            {
                string describeError = Invoker.CheckKnownArguments("DescribeUnityTool", call.Arguments, DescribeToolArguments, ignoreCase: true);
                string nameKey = describeError == null ? ToolResultRequest.ResolveKey(call.Arguments, "name", true, out describeError) : null;
                if (describeError != null)
                {
                    call.SetError(describeError, null, -32602);
                    return true;
                }
                string name = (nameKey != null ? call.Arguments[nameKey].AsString : null) ?? "";
                var sw = Stopwatch.StartNew();
                AgentLogger.Info(LogTag.MCP, $"Executing: {call.ToolName}");
                string res = Handlers.ImplDescribeTool(name);
                sw.Stop();
                AgentLogger.Debug(LogTag.MCP, $"meta DescribeUnityTool name={name} textBytes={res.Length} elapsed={sw.ElapsedMilliseconds}ms");
                call.SetResult(res);
                return true;
            }
            return false;
        }

        // ─── Tool lookup ───

        static ToolRegistry.ToolInfo? FindTool(string name)
        {
            foreach (var info in ToolRegistry.GetAllTools())
            {
                if (info.method == null) continue;
                if (string.Equals(info.method.Name, name, StringComparison.OrdinalIgnoreCase))
                    return info;
            }
            return null;
        }

        internal static string ToolNotFoundMessage(string name, List<string> suggestions) =>
            $"Tool '{name}' not found. " + (suggestions.Count == 0
                ? "Search by keyword with SearchUnityTool." : "Did you mean: " + string.Join(", ", suggestions));

        internal static List<string> SuggestSimilar(string name)
        {
            var exposeRisk = AgentSettings.MCPServerExposeRisk;
            return ToolRegistry.GetAllTools()
                .Where(t => t.method != null && (int)t.resolvedRisk <= (int)exposeRisk
                    && AgentSettings.IsToolEnabled(t.method.Name, t.isExternal))
                .Select(t => t.method.Name)
                .Where(n => Handlers.IsComponentLookup(name, n)
                         || n.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0
                         || name.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0
                         || (name.Length >= 5 && name.Length <= 128 && EditDistance(name, n, 2) <= 2))
                .OrderByDescending(n => Handlers.IsComponentLookup(name, n))
                .ThenBy(n => n, StringComparer.Ordinal)
                .Take(5)
                .ToList();
        }
    }
}
