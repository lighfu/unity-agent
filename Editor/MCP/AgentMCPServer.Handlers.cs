using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AjisaiFlow.UnityAgent.SDK;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// AgentMCPServer 用の JSON-RPC ハンドラ群。スレッドセーフな読み取り系のみ
    /// (`initialize`, `tools/list`, `ping`) 。ツール実行は <see cref="Invoker"/>。
    /// </summary>
    internal static class Handlers
    {
        const string ServerName = "UnityAgent";

        public static JNode HandleInitialize(JNode paramsNode)
        {
            string version = GetPackageVersion();
            string protocolVersion = MCPHttpProtocol.NegotiateProtocolVersion(paramsNode);
            return JNode.Obj(
                ("protocolVersion", JNode.Str(protocolVersion)),
                ("capabilities", JNode.Obj(
                    ("experimental", JNode.Obj()),
                    ("prompts", JNode.Obj(("listChanged", JNode.Bool(false)))),
                    ("resources", JNode.Obj(
                        ("subscribe", JNode.Bool(false)),
                        ("listChanged", JNode.Bool(false)))),
                    ("tools", JNode.Obj(("listChanged", JNode.Bool(true))))
                )),
                ("serverInfo", JNode.Obj(
                    ("name", JNode.Str(ServerName)),
                    ("version", JNode.Str(version))
                ))
            );
        }

        /// <summary>
        /// MCP 経由で公開するのはメタツールと GetUnityAgentInfo だけ。
        /// 実際の ~456 Unity ツールは <see cref="Invoker"/> 内で名前ディスパッチする。
        /// これにより Claude Code の Zod validator の 60 秒タイムアウト問題を回避する。
        ///
        /// GetUnityAgentInfo は専用の実装を持たない。名前が [AgentTool] と一致して
        /// いるので <see cref="Invoker"/> の通常の名前ディスパッチがそのまま拾い、引数バインドと
        /// メインスレッド投入は既存経路が処理する。ここに要るのはスキーマだけ。
        /// </summary>
        public static JNode HandleToolsList(JNode _)
        {
            var tools = new List<JNode>
            {
                BuildSearchToolSchema(),
                BuildDescribeToolSchema(),
                BuildExecuteToolSchema(),
                BuildBatchToolSchema(),
                BuildAgentInfoToolSchema(),
            };
            return JNode.Obj(("tools", JNode.Arr(tools.ToArray())));
        }

        static JNode BuildSearchToolSchema() => JNode.Obj(
            ("name", JNode.Str("SearchUnityTool")),
            ("description", JNode.Str(
                "Search for Unity Editor tools by keyword. Returns matching tool names with short descriptions. " +
                "Use format='json' for argument schemas of several tools at once, e.g. query='GetConsoleLogs InspectGameObject'. " +
                "Use DescribeUnityTool for full documentation. Continue the search with offset=page.nextOffset.")),
            ("inputSchema", JNode.Obj(
                ("type", JNode.Str("object")),
                ("properties", JNode.Obj(
                    ("query", JNode.Obj(
                        ("type", JNode.Str("string")),
                        ("description", JNode.Str("Keyword to search in tool names, descriptions, and categories. Example: 'gameobject create', 'animator', 'blendshape'.")))),
                    ("limit", JNode.Obj(
                        ("type", JNode.Str("integer")),
                        ("description", JNode.Str("Maximum number of results to return. Default 20.")),
                        ("minimum", JNode.Num(1)),
                        ("maximum", JNode.Num(200)),
                        ("default", JNode.Num(20)))),
                    ("offset", JNode.Obj(("type", JNode.Str("integer")), ("minimum", JNode.Num(0)), ("default", JNode.Num(0)))),
                    ("format", JNode.Obj(
                        ("type", JNode.Str("string")),
                        ("enum", JNode.Arr(JNode.Str("text"), JNode.Str("json"))),
                        ("default", JNode.Str("text")),
                        ("description", JNode.Str("json returns tools with risk and inputSchema (required, types and defaults). Use a small limit for focused results."))))
                )),
                ("required", JNode.Arr(JNode.Str("query")))
            ))
        );

        static JNode BuildDescribeToolSchema() => JNode.Obj(
            ("name", JNode.Str("DescribeUnityTool")),
            ("description", JNode.Str(
                "Get full parameter schema and documentation for a specific Unity tool. " +
                "Call this before ExecuteUnityTool to learn what arguments to pass.")),
            ("inputSchema", JNode.Obj(
                ("type", JNode.Str("object")),
                ("properties", JNode.Obj(
                    ("name", JNode.Obj(
                        ("type", JNode.Str("string")),
                        ("description", JNode.Str("Tool name (case-insensitive). Obtain via SearchUnityTool.")))
                    ))),
                ("required", JNode.Arr(JNode.Str("name")))
            ))
        );

        static JNode BuildBatchToolSchema()
        {
            var item = JNode.Obj(
                ("type", JNode.Str("object")), ("additionalProperties", JNode.Bool(false)),
                ("required", JNode.Arr(JNode.Str("name"))),
                ("properties", JNode.Obj(
                    ("name", JNode.Obj(("type", JNode.Str("string")),
                        ("enum", JNode.Arr(Invoker.BatchNames.Select(n => JNode.Str(n)).ToArray())))),
                    ("arguments", JNode.Obj(("type", JNode.Str("object")))))));
            var calls = JNode.Obj(("type", JNode.Str("array")), ("minItems", JNode.Num(1)),
                ("maxItems", JNode.Num(Invoker.MaxBatchCalls)), ("items", item));
            return JNode.Obj(("name", JNode.Str("ExecuteUnityBatch")),
                ("description", JNode.Str("Run 1-8 approved read-only queries in order. Each result has ok and text, snapshot or error. Check each item. Use ReadUnityToolResultPage for long results.")),
                ("inputSchema", JNode.Obj(("type", JNode.Str("object")), ("additionalProperties", JNode.Bool(false)),
                    ("properties", JNode.Obj(("calls", calls))), ("required", JNode.Arr(JNode.Str("calls"))))));
        }

        // Mirrored by the Bridge's ExecuteUnityTool schema (main.go handleToolsList); keep both in step.
        internal const string DetachDescriptionSuffix =
            "On timeout or detach, the reply carries a callId; read the outcome with ExecuteUnityTool(name='GetToolCallResult', arguments={callId}) " +
            "before retrying. Calls are never retried automatically.";

        internal const string DetachArgumentDescription =
            "0 = wait for completion (up to 120 s). N>0: if the tool has not finished after N seconds, return its callId and state " +
            "instead of waiting; the call keeps running (a tool holding the main thread cannot be interrupted). " +
            "Use a value below your client's own timeout, e.g. 45.";

        static JNode BuildExecuteToolSchema() => JNode.Obj(
            ("name", JNode.Str("ExecuteUnityTool")),
            ("description", JNode.Str(
                "Execute a Unity Editor tool by name. Arguments are passed as a JSON object keyed by parameter name. " +
                "Use DescribeUnityTool to find the exact argument names and types. Long results return a " +
                "text snapshot page; continue with ReadUnityToolResultPage(resultId, offset=page.nextOffset). " +
                "resultOffset/resultLimit/resultMaxChars apply to completed result text, outside arguments. " +
                DetachDescriptionSuffix)),
            ("inputSchema", JNode.Obj(
                ("type", JNode.Str("object")),
                ("properties", JNode.Obj(
                    ("name", JNode.Obj(
                        ("type", JNode.Str("string")),
                        ("description", JNode.Str("Exact tool name. Obtain via SearchUnityTool.")))),
                    ("arguments", JNode.Obj(
                        ("type", JNode.Str("object")),
                        ("description", JNode.Str("Parameters as a JSON object. Keys must match the tool's parameter names; common target aliases (gameObjectName/goName/name, avatarRootName/avatarName, titleContains/windowTitleContains) are read as the tool's own name when unambiguous, with an Info line. Example: {\"gameObjectName\":\"MyObject\"}.")),
                        ("additionalProperties", JNode.Bool(true)))),
                    ("resultOffset", JNode.Obj(("type", JNode.Str("integer")), ("minimum", JNode.Num(0)), ("default", JNode.Num(0)))),
                    ("resultLimit", JNode.Obj(("type", JNode.Str("integer")), ("minimum", JNode.Num(1)), ("maximum", JNode.Num(200)), ("default", JNode.Num(50)))),
                    ("resultMaxChars", JNode.Obj(("type", JNode.Str("integer")), ("minimum", JNode.Num(1024)), ("maximum", JNode.Num(32768)), ("default", JNode.Num(8192)))),
                    ("detachAfterSeconds", JNode.Obj(
                        ("type", JNode.Str("integer")),
                        ("minimum", JNode.Num(0)),
                        ("maximum", JNode.Num(ToolResultRequest.MaxDetachAfterSeconds)),
                        ("default", JNode.Num(0)),
                        ("description", JNode.Str(DetachArgumentDescription))))
                )),
                ("required", JNode.Arr(JNode.Str("name"), JNode.Str("arguments")))
            ))
        );

        static JNode BuildAgentInfoToolSchema() => JNode.Obj(
            ("name", JNode.Str("GetUnityAgentInfo")),
            ("description", JNode.Str(
                "Report what this UnityAgent install is: UnityAgent version, Unity version and project, " +
                "how many tools are registered and how many are reachable over MCP, which optional VRChat / " +
                "avatar packages are installed (with versions), and how the MCP server is wired up. " +
                "Call this once at the start of a session — the tool surface is not constant between " +
                "installs because optional packages compile whole tool modules in or out, so 'that tool " +
                "does not exist' usually means the package is absent rather than the build being broken.")),
            ("inputSchema", JNode.Obj(
                ("type", JNode.Str("object")),
                ("properties", JNode.Obj(
                    ("detail", JNode.Obj(
                        ("type", JNode.Str("string")),
                        ("enum", JNode.Arr(JNode.Str("brief"), JNode.Str("full"), JNode.Str("connection"))),
                        ("description", JNode.Str("'connection' returns JSON with the editor PID, project root, active scene and MCP settings. 'brief' gives a summary, and 'full' adds package versions, tool counts and render settings.")),
                        ("default", JNode.Str("brief"))))
                )),
                ("required", JNode.Arr())
            ))
        );

        // ─── Meta-tool implementations (called from Invoker) ───

        /// <summary>SearchUnityTool の実装。マッチしたツール名と概要を改行区切りで返す。</summary>
        public static string ImplSearchTool(string query, int limit, int offset = 0, bool json = false)
        {
            if (offset < 0 || limit < 1 || limit > ToolResultPager.MaximumLimit)
                return "Error: SearchUnityTool offset must be non-negative and limit must be between 1 and 200.";
            if (string.IsNullOrWhiteSpace(query))
                return "Error: 'query' is required.";

            var exposeRisk = AgentSettings.MCPServerExposeRisk;
            var tokens = query.Split(new[] { ' ', ',', '\r', '\n', '\t' }, System.StringSplitOptions.RemoveEmptyEntries);
            var matches = new List<(int score, string name, string desc, string category, ToolRisk risk, MethodInfo method, bool batchable)>();
            var seen = new HashSet<string>(System.StringComparer.Ordinal);

            foreach (var info in ToolRegistry.GetAllTools())
            {
                var method = info.method;
                if (method == null) continue;
                if (!AgentSettings.IsToolEnabled(method.Name, info.isExternal)) continue;
                if ((int)info.resolvedRisk > (int)exposeRisk) continue;
                if (!seen.Add(method.Name)) continue;

                string name = method.Name;
                string desc = info.attribute?.Description ?? "";
                string category = info.attribute?.Category ?? "";

                int score = MatchScore(name, desc, category, tokens);
                if (score > 0)
                    matches.Add((score, name, desc, category, info.resolvedRisk, method, json && Invoker.CanBatch(info)));
            }

            matches.Sort((a, b) =>
            {
                int score = b.score.CompareTo(a.score);
                return score != 0 ? score : System.StringComparer.Ordinal.Compare(a.name, b.name);
            });
            int take = offset < matches.Count ? System.Math.Min(limit, matches.Count - offset) : 0;

            JNode Page(int returned)
            {
                int remaining = offset < matches.Count ? matches.Count - offset - returned : 0;
                return JNode.Obj(("total", JNode.Num(matches.Count)), ("offset", JNode.Num(offset)),
                    ("limit", JNode.Num(limit)), ("returned", JNode.Num(returned)), ("remaining", JNode.Num(remaining)),
                    ("hasMore", JNode.Bool(remaining > 0)), ("nextOffset", remaining > 0 ? JNode.Num(offset + returned) : JNode.NullNode));
            }

            if (json)
            {
                // End a page between complete schemas so the default MCP text budget doesn't
                // split JSON. A single oversized schema still uses normal snapshot paging.
                var tools = JNode.Arr();
                int budget = ToolResultPager.DefaultMaxChars - 256; // envelope and page metadata
                for (int i = 0; i < take; i++)
                {
                    var m = matches[offset + i];
                    var item = JNode.Obj(("name", JNode.Str(m.name)), ("risk", JNode.Str(m.risk.ToString())),
                        ("batchable", JNode.Bool(m.batchable)),
                        ("category", JNode.Str(m.category)), ("description", JNode.Str(ShortDescription(m.desc))),
                        ("inputSchema", Schema.BuildInputSchema(m.method)));
                    budget -= item.ToJson().Length + 1;
                    if (budget < 0 && i > 0) break;
                    tools.AsArray.Add(item);
                }
                return JNode.Obj(("tools", tools), ("page", Page(tools.Count))).ToJson();
            }

            var sb = new System.Text.StringBuilder();
            sb.Append($"Found {matches.Count} tools (showing {take}):\n\n");
            for (int i = 0; i < take; i++)
            {
                var m = matches[offset + i];
                sb.Append($"• {m.name}");
                if (!string.IsNullOrEmpty(m.category)) sb.Append($" [{m.category}]");
                sb.Append($" (Risk: {m.risk})\n");
                if (!string.IsNullOrEmpty(m.desc))
                {
                    sb.Append("    ").Append(ShortDescription(m.desc)).Append('\n');
                }
            }
            sb.Append("\nPage: ").Append(Page(take).ToJson());
            return sb.ToString();
        }

        static string ShortDescription(string desc)
        {
            if (desc.Length > 180)
                desc = desc.Substring(0, char.IsHighSurrogate(desc[179]) ? 179 : 180) + "...";
            return desc.Replace("\r", " ").Replace("\n", " ");
        }

        // Discovery hints only. Never execute a different tool on the caller's behalf.
        internal static bool IsComponentLookup(string query, string name) =>
            name == "InspectGameObject" && (string.Equals(query, "GetComponents", System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(query, "ListComponents", System.StringComparison.OrdinalIgnoreCase));

        static int MatchScore(string name, string desc, string category, string[] tokens)
        {
            int score = 0;
            foreach (var tok in tokens)
            {
                if (string.Equals(name, tok, System.StringComparison.OrdinalIgnoreCase)) { score += 100; continue; }
                if (IsComponentLookup(tok, name)) { score += 50; continue; }
                if (name.IndexOf(tok, System.StringComparison.OrdinalIgnoreCase) >= 0) score += 10;
                if (desc.IndexOf(tok, System.StringComparison.OrdinalIgnoreCase) >= 0) score += 3;
                if (category.IndexOf(tok, System.StringComparison.OrdinalIgnoreCase) >= 0) score += 2;
            }
            return score;
        }

        /// <summary>DescribeUnityTool の実装。特定ツールの詳細スキーマを人間可読形式で返す。</summary>
        public static string ImplDescribeTool(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Error: 'name' is required.";

            var exposeRisk = AgentSettings.MCPServerExposeRisk;
            foreach (var info in ToolRegistry.GetAllTools())
            {
                var method = info.method;
                if (method == null) continue;
                if (!string.Equals(method.Name, name, System.StringComparison.OrdinalIgnoreCase)) continue;
                if (!AgentSettings.IsToolEnabled(method.Name, info.isExternal))
                    return $"Error: Tool '{name}' is disabled.";
                if ((int)info.resolvedRisk > (int)exposeRisk)
                    return "Error: " + MCPRiskLimit.Rejection(method.Name, info, exposeRisk);

                var sb = new System.Text.StringBuilder();
                sb.Append($"# {method.Name}\n");
                if (!string.IsNullOrEmpty(info.attribute?.Category))
                    sb.Append($"**Category:** {info.attribute.Category}\n");
                sb.Append($"**Risk:** {info.resolvedRisk}\n");
                if (info.isExternal && !string.IsNullOrEmpty(info.assemblyName))
                    sb.Append($"**Assembly:** {info.assemblyName}\n");
                sb.Append('\n');
                if (!string.IsNullOrEmpty(info.attribute?.Description))
                {
                    sb.Append(info.attribute.Description.Replace("\r\n", "\n").Replace("\r", "\n"));
                    sb.Append("\n\n");
                }

                var parameters = method.GetParameters();
                if (parameters.Length == 0)
                {
                    sb.Append("**Parameters:** (none)\n");
                }
                else
                {
                    sb.Append("**Parameters:**\n");
                    foreach (var p in parameters)
                    {
                        sb.Append($"- `{p.Name}` ({p.ParameterType.Name})");
                        if (p.HasDefaultValue)
                            sb.Append($" = {p.DefaultValue ?? "null"}");
                        else
                            sb.Append(" *(required)*");
                        // 対象を指す引数の別名 (#36)。Invoker / チャット経路が読み替えるものと同じ表。
                        var aliases = TargetArgumentAliases.AcceptedAliases(method, parameters, p.Name);
                        if (aliases.Count > 0)
                            sb.Append(" (also accepted: ").Append(string.Join(", ", aliases)).Append(')');
                        sb.Append('\n');
                    }
                }
                sb.Append("\n**Usage:** ExecuteUnityTool(name=\"").Append(method.Name).Append("\", arguments={...})");
                sb.Append("\n**Result paging:** ExecuteUnityTool envelope resultOffset=0, resultLimit=50 (1..200), resultMaxChars=8192 (1024..32768). " +
                    "These do not replace the tool's arguments.offset/limit. Long results include resultId, text and page.nextOffset; " +
                    "read further pages with ExecuteUnityTool(name=\"ReadUnityToolResultPage\", arguments={\"resultId\":\"...\",\"offset\":...}). " +
                    "Continuation reads the completed snapshot and never executes the original action again.");
                sb.Append("\n**Long calls:** envelope detachAfterSeconds=N (1..").Append(ToolResultRequest.MaxDetachAfterSeconds)
                  .Append(") replies with a callId after N seconds while the call keeps running. On a timeout or detach, read the outcome with " +
                    "ExecuteUnityTool(name=\"GetToolCallResult\", arguments={\"callId\":\"...\"}) before running the tool again.");
                return sb.ToString();
            }
            return "Error: " + Invoker.ToolNotFoundMessage(name, Invoker.SuggestSimilar(name));
        }

        /// <summary>
        /// initialize が返す serverInfo.version。
        /// 以前は Assembly.Version を返していたが、このアセンブリに [assembly: AssemblyVersion] が
        /// 無いため実際には常に "0.0.0.0" になっていた。接続してきたクライアントが見る唯一の
        /// バージョンなので、package.json 由来の実バージョン (UpdateChecker.CurrentVersion) を返す。
        /// </summary>
        static string GetPackageVersion()
        {
            try
            {
                var version = UpdateChecker.CurrentVersion;
                return string.IsNullOrEmpty(version) ? "0.0.0" : version;
            }
            catch
            {
                return "0.0.0";
            }
        }
    }

    /// <summary>
    /// MethodInfo → MCP/JSON Schema 変換。
    /// </summary>
    internal static class Schema
    {
        public static JNode BuildToolDescriptor(MethodInfo method, ToolRegistry.ToolInfo info)
        {
            var attr = info.attribute;

            // description: 基本説明のみ (メタデータは省略して schema サイズを削減)
            string desc = (attr?.Description ?? method.Name)
                .Replace("\r\n", " ")
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Replace("\t", " ");

            return JNode.Obj(
                ("name", JNode.Str(method.Name)),
                ("description", JNode.Str(desc)),
                ("inputSchema", BuildInputSchema(method))
            );
        }

        internal static JNode BuildInputSchema(MethodInfo method)
        {
            var parameters = method.GetParameters();
            var propertyPairs = new List<(string, JNode)>();
            var required = new List<JNode>();

            foreach (var p in parameters)
            {
                propertyPairs.Add((p.Name, BuildParameterSchema(p)));
                if (!p.HasDefaultValue)
                    required.Add(JNode.Str(p.Name));
            }

            return JNode.Obj(
                ("type", JNode.Str("object")),
                ("properties", JNode.Obj(propertyPairs.ToArray())),
                ("required", JNode.Arr(required.ToArray()))
            );
        }

        static JNode BuildParameterSchema(ParameterInfo p)
        {
            string jsonType;
            var t = p.ParameterType;

            if (t == typeof(string))
                jsonType = "string";
            else if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte))
                jsonType = "integer";
            else if (t == typeof(float) || t == typeof(double) || t == typeof(decimal))
                jsonType = "number";
            else if (t == typeof(bool))
                jsonType = "boolean";
            else
                jsonType = "string";

            var pairs = new List<(string, JNode)>
            {
                ("type", JNode.Str(jsonType)),
            };

            if (p.HasDefaultValue && p.DefaultValue != null)
            {
                switch (jsonType)
                {
                    case "integer":
                    case "number":
                        if (double.TryParse(
                                System.Convert.ToString(p.DefaultValue, System.Globalization.CultureInfo.InvariantCulture),
                                System.Globalization.NumberStyles.Float,
                                System.Globalization.CultureInfo.InvariantCulture,
                                out double dv))
                            pairs.Add(("default", JNode.Num(dv)));
                        break;
                    case "boolean":
                        if (p.DefaultValue is bool bv)
                            pairs.Add(("default", JNode.Bool(bv)));
                        break;
                    default:
                        pairs.Add(("default", JNode.Str(p.DefaultValue.ToString())));
                        break;
                }
            }

            return JNode.Obj(pairs.ToArray());
        }
    }
}
