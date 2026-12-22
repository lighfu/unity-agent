using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// UnityAgent が他のエージェントに向けて公開する MCP サーバー (HTTP 上の JSON-RPC 2.0)。
    /// 外部クライアント (Claude Code, Cursor 等) は HTTP POST /mcp でツール呼び出しを行う。
    ///
    /// スレッドモデル:
    ///   - HttpListener 受信ループはバックグラウンドスレッド。
    ///   - JSON-RPC のパースもバックグラウンドで行い、ツール実行が必要な場合は
    ///     メインスレッドキューに積んで <see cref="EditorApplication.update"/> で drain する。
    ///   - バックグラウンドスレッドは ManualResetEventSlim で結果を待機し、HTTP レスポンスを返却する。
    /// </summary>
    internal sealed class AgentMCPServer
    {
        const string EndpointPath = "/mcp";
        const int MaxRequestBodyBytes = 2 * 1024 * 1024; // 2MB
        const int DefaultCallTimeoutMs = 120_000;

        /// <summary>
        /// How long tools/call waits for a queued call before answering -32001 with its callId (#37).
        /// A field only so the regression harness can shorten it; production never changes it.
        /// </summary>
        internal static int CallTimeoutMs = DefaultCallTimeoutMs;

        const int MainThreadStallThresholdMs = MainThreadWatchdog.DefaultStallThresholdMs;

        /// <summary>
        /// OAuth /token レスポンスの expires_in。ローカル専用なので 1 年 (31,536,000 秒) を静的に返す。
        /// Claude Code の MCP SDK は短命トークンだと頻繁に再発行を求めるため、実害無く長期化する。
        /// </summary>
        const int OAuthTokenExpiresInSeconds = 365 * 24 * 60 * 60;

        static AgentMCPServer _shared;

        /// <summary>プロセス内で 1 インスタンスを共有する。</summary>
        public static AgentMCPServer Shared => _shared ??= new AgentMCPServer();

        HttpListener _listener;
        Thread _listenerThread;
        volatile bool _running;
        int _port;
        string _token;

        readonly object _queueLock = new object();
        readonly Queue<PendingCall> _pendingCalls = new Queue<PendingCall>();
        bool _pumpRegistered;

        // ─── OAuth の許可 (/authorize で利用者に確かめてから /token でトークンを渡す) ───
        /// <summary>/authorize が Unity の確認ダイアログの答えを待つ上限。</summary>
        const int OAuthConsentTimeoutMs = 180_000;
        /// <summary>「拒否」のあと、次の /authorize を受けるまでの間。同じページが確認を出し続けるのを止める。</summary>
        const int OAuthDeniedCooldownSeconds = 30;

        sealed class OAuthConsentRequest
        {
            public string ClientId;
            public string RedirectUri;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public volatile bool Approved;
            public volatile bool Shown;
            public volatile bool Cancelled;
        }

        readonly MCPLocalOAuth _oauth = new MCPLocalOAuth();
        readonly object _consentLock = new object();
        OAuthConsentRequest _pendingConsent;
        DateTime _consentDeniedUntilUtc = DateTime.MinValue;

        public bool IsRunning => _running;
        public int Port => _port;
        public string Endpoint => _running ? $"http://localhost:{_port}{EndpointPath}" : "";

        /// <summary>起動回数の粗いカウンタ (UI 表示用)。</summary>
        public int TotalCallsServed { get; private set; }

        /// <summary>
        /// 外部エージェントからツール呼び出しが到着したときに発火するイベント。
        /// UnityAgentWindow 等の UI 層がチャット表示するために購読する。
        /// <see cref="PumpMainThread"/> から main thread で呼ばれる。
        /// </summary>
        public static event Action<string /*toolName*/, string /*argsJson*/> OnCallStart;

        /// <summary>ツール呼び出しが完了したときに発火するイベント。</summary>
        public static event Action<string /*toolName*/, string /*resultOrError*/, bool /*isError*/> OnCallFinish;

        /// <summary>
        /// AskUser 等でユーザー選択待ちになったときに発火するイベント。
        /// UnityAgentWindow が Choice エントリを chat に追加するために購読する。
        /// 既に <see cref="UserChoiceState.IsPending"/> は true になっている前提。
        /// </summary>
        public static event Action OnUserChoiceRequested;

        internal static void RaiseCallStart(string toolName, string argsJson)
        {
            try { OnCallStart?.Invoke(toolName, argsJson); } catch { }
        }

        internal static void RaiseCallFinish(string toolName, string resultOrError, bool isError)
        {
            try { OnCallFinish?.Invoke(toolName, resultOrError, isError); } catch { }
        }

        internal static void RaiseUserChoiceRequested()
        {
            try { OnUserChoiceRequested?.Invoke(); } catch { }
        }

        // ─── Lifecycle ───

        public void Start(int port, string token)
        {
            if (_running) return;
            if (port <= 0 || port > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));
            if (string.IsNullOrEmpty(token))
                throw new ArgumentException("Token must not be empty.", nameof(token));

            _port = port;
            _token = token;
            ListenerThreadTools.RefreshReaderGateOnMainThread();

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://localhost:{port}/");

            try
            {
                _listener.Start();
            }
            catch (Exception ex)
            {
                _listener?.Close();
                _listener = null;
                AgentLogger.Error(LogTag.MCP, $"MCP Server failed to bind port {port}: {ex.Message}");
                throw;
            }

            _running = true;
            MainThreadWatchdog.Reset();
            _listenerThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "UnityAgent-MCPServer"
            };
            _listenerThread.Start();

            RegisterPump();
            AgentLogger.Info(LogTag.MCP, $"MCP Server started at http://localhost:{port}{EndpointPath} (token.len={token?.Length ?? 0}, timeoutMs={CallTimeoutMs}, maxBody={MaxRequestBodyBytes})");
        }

        public void Stop()
        {
            if (!_running) return;
            _running = false;

            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            _listener = null;
            _listenerThread = null;

            // 保留中の呼び出しをすべてキャンセル応答にする
            lock (_queueLock)
            {
                while (_pendingCalls.Count > 0)
                {
                    var call = _pendingCalls.Dequeue();
                    call.AbortBeforeStart("Server stopped before call could be dispatched.");
                }
            }

            // 許可を待っている /authorize を放す。Stop 後は pump が回らず、確認を出せない。
            lock (_consentLock)
            {
                if (_pendingConsent != null)
                {
                    _pendingConsent.Cancelled = true;
                    _pendingConsent.Done.Set();
                    _pendingConsent = null;
                }
            }

            UnregisterPump();
            AgentLogger.Info(LogTag.MCP, $"MCP Server stopped. (served={TotalCallsServed})");
        }

        /// <summary>静的ヘルパ。Window / Menu 等からの呼び出し用。</summary>
        public static void StartShared()
        {
            var s = Shared;
            if (s.IsRunning) return;
            int port = AgentSettings.MCPServerPort;
            string token = AgentSettings.EnsureMCPServerToken();
            try
            {
                s.Start(port, token);
            }
            catch (Exception ex)
            {
                AgentLogger.Error(LogTag.MCP, $"MCP Server start failed: {ex.Message}");
            }
        }

        public static void StopShared()
        {
            _shared?.Stop();
        }

        // ─── HTTP listener loop (background thread) ───

        void ListenLoop()
        {
            while (_running)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch (Exception ex)
                {
                    // 正常 Stop: Stop() が _running=false を立てて listener.Stop() するため
                    // GetContext が例外化する。その場合は無言 break が正しい。
                    // _running が true のまま例外が飛んできた場合は、listener が予期せず死んだ可能性が高い。
                    if (_running)
                    {
                        AgentLogger.Error(LogTag.MCP,
                            $"MCP Server ListenLoop died unexpectedly: {ex.GetType().Name}: {ex.Message}");
                        _running = false;
                    }
                    break;
                }

                // 並行処理: SSE stream (GET /mcp) が長期保持されるため、
                // ListenLoop をブロックしないよう ThreadPool に流す。
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        HandleRequest(ctx);
                    }
                    catch (Exception ex)
                    {
                        AgentLogger.Warning(LogTag.MCP, $"MCP Server request error: {ex.Message}");
                        TraceLog($"EXCEPTION {ex}");
                        TryWriteError(ctx, 500, "Internal error");
                    }
                });
            }
        }

        void HandleRequest(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;

            // デバッグログ: 認証系の問題調査用
            // 注: User-Agent / path / method / Accept はリモート入力なので、ログに貼る前に
            // CRLF や制御文字を落として log-injection / ANSI 注入を防ぐ。
            string remote = SanitizeForLog(req.RemoteEndPoint?.ToString(), 64);
            string ua = SanitizeForLog(req.UserAgent, 200);
            string safeMethod = SanitizeForLog(req.HttpMethod, 16);
            string safePath = SanitizeForLog(req.Url.AbsolutePath, 200);
            string safeAccept = SanitizeForLog(req.Headers["Accept"], 200);
            string safeCt = SanitizeForLog(req.ContentType, 120);
            TraceLog($"REQ {safeMethod} {safePath} remote={remote} len={req.ContentLength64} ct={safeCt} auth={(req.Headers["Authorization"] != null ? "present" : "MISSING")} accept={safeAccept} ua={ua}");

            string originHeader = req.Headers[MCPHttpProtocol.HeaderOrigin];
            if (!MCPHttpProtocol.IsAllowedOrigin(originHeader))
            {
                string safeOrigin = SanitizeForLog(originHeader, 200);
                AgentLogger.Warning(LogTag.MCP, $"Rejected MCP HTTP request with non-local Origin={safeOrigin} remote={remote}");
                WriteJson(req, resp, 403, "{\"error\":\"forbidden_origin\"}");
                return;
            }

            // CORS (ローカルツール用)
            resp.AddHeader("Access-Control-Allow-Origin", MCPHttpProtocol.GetCorsAllowOriginValue(originHeader));
            if (!string.IsNullOrWhiteSpace(originHeader))
                resp.AddHeader("Vary", "Origin");
            resp.AddHeader("Access-Control-Allow-Methods", "GET, POST, DELETE, OPTIONS");
            resp.AddHeader("Access-Control-Allow-Headers",
                "Content-Type, Authorization, MCP-Protocol-Version, Mcp-Session-Id, Last-Event-ID");
            resp.AddHeader("Access-Control-Expose-Headers", "MCP-Protocol-Version, Mcp-Session-Id");

            if (req.HttpMethod == "OPTIONS")
            {
                resp.StatusCode = 204;
                resp.ContentLength64 = 0;
                resp.OutputStream.Close();
                return;
            }

            string path = req.Url.AbsolutePath;

            // GET / → 簡易ヘルスエンドポイント (Authorization 不要)
            if (req.HttpMethod == "GET" && (path == "/" || path == "/health"))
            {
                AgentLogger.Debug(LogTag.MCP, $"oauth health probe remote={remote} path={path}");
                WriteJson(resp, 200, $"{{\"server\":\"UnityAgent\",\"endpoint\":\"{EndpointPath}\",\"status\":\"ok\"}}");
                return;
            }

            // ── OAuth 2.1 discovery (minimal flow) ──
            // Claude Code の MCP SDK は OAuth discovery が完全に通らないと
            // 「authenticated」扱いにならない。発行する access_token は設定画面と同じ静的トークンだが、
            // /authorize で利用者が Unity の画面で許可したときだけ /token から渡す。
            string origin = $"http://localhost:{_port}";

            // RFC 9728: Protected Resource Metadata
            if (req.HttpMethod == "GET" && (
                path == "/.well-known/oauth-protected-resource" ||
                path == "/.well-known/oauth-protected-resource/mcp"))
            {
                AgentLogger.Debug(LogTag.MCP, $"oauth discovery protected-resource path={path} remote={remote}");
                string md = "{" +
                    "\"resource\":\"" + origin + EndpointPath + "\"," +
                    "\"authorization_servers\":[\"" + origin + "\"]," +
                    "\"bearer_methods_supported\":[\"header\"]," +
                    "\"resource_name\":\"UnityAgent\"" +
                    "}";
                WriteJson(resp, 200, md);
                return;
            }

            // RFC 8414: Authorization Server Metadata
            if (req.HttpMethod == "GET" && (
                path == "/.well-known/oauth-authorization-server" ||
                path == "/.well-known/oauth-authorization-server/mcp" ||
                path == "/.well-known/openid-configuration" ||
                path == "/.well-known/openid-configuration/mcp" ||
                path == "/mcp/.well-known/openid-configuration"))
            {
                AgentLogger.Debug(LogTag.MCP, $"oauth discovery authz-server path={path} remote={remote}");
                string md = "{" +
                    "\"issuer\":\"" + origin + "\"," +
                    "\"authorization_endpoint\":\"" + origin + "/authorize\"," +
                    "\"token_endpoint\":\"" + origin + "/token\"," +
                    "\"registration_endpoint\":\"" + origin + "/register\"," +
                    "\"response_types_supported\":[\"code\"]," +
                    "\"response_modes_supported\":[\"query\"]," +
                    "\"grant_types_supported\":[\"authorization_code\"]," +
                    "\"token_endpoint_auth_methods_supported\":[\"none\"]," +
                    "\"code_challenge_methods_supported\":[\"S256\",\"plain\"]," +
                    "\"scopes_supported\":[\"mcp\"]" +
                    "}";
                WriteJson(resp, 200, md);
                return;
            }

            // RFC 7591: Dynamic Client Registration
            if (req.HttpMethod == "POST" && path == "/register")
            {
                AgentLogger.Debug(LogTag.MCP, $"oauth register → client=unity-agent-local remote={remote}");
                long nowSec = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                string clientMd = "{" +
                    "\"client_id\":\"unity-agent-local\"," +
                    "\"client_id_issued_at\":" + nowSec + "," +
                    "\"grant_types\":[\"authorization_code\"]," +
                    "\"response_types\":[\"code\"]," +
                    "\"redirect_uris\":[]," +
                    "\"token_endpoint_auth_method\":\"none\"" +
                    "}";
                // client metadata の中身は使わないが、読み捨てないと応答が RST になり得る。
                WriteJson(req, resp, 201, clientMd);
                return;
            }

            // RFC 6749: Authorization endpoint。
            // Unity の画面で利用者が許可したときだけ認可コードを発行する。
            if (req.HttpMethod == "GET" && path == "/authorize")
            {
                HandleAuthorize(req, resp, remote);
                return;
            }

            // RFC 6749: Token endpoint — /authorize で許可して発行した認可コード (と PKCE) を確かめてから返す。
            if (req.HttpMethod == "POST" && path == "/token")
            {
                HandleToken(req, resp, remote);
                return;
            }

            if (path != EndpointPath)
            {
                WriteJson(req, resp, 404, "{\"error\":\"not_found\"}");
                return;
            }

            string protocolHeader = req.Headers[MCPHttpProtocol.HeaderProtocolVersion];
            if (!MCPHttpProtocol.IsValidProtocolVersionHeader(protocolHeader))
            {
                WriteJson(req, resp, 400,
                    "{\"error\":\"unsupported_protocol_version\",\"supported\":[\"" +
                    MCPHttpProtocol.LatestProtocolVersion + "\",\"" +
                    MCPHttpProtocol.DefaultProtocolVersionWhenHeaderMissing +
                    "\",\"2024-11-05\"]}");
                return;
            }
            resp.Headers[MCPHttpProtocol.HeaderProtocolVersion] =
                MCPHttpProtocol.GetEffectiveProtocolVersionForHeader(protocolHeader);

            // GET /mcp (Accept: text/event-stream) → MCP Streamable HTTP の
            // サーバー送信イベントチャネル。Claude Code はこれが貼れないと
            // 「capabilities: none」扱いにするため、認証が通っていれば空ストリームを維持する。
            if (req.HttpMethod == "GET")
            {
                string accept = req.Headers["Accept"] ?? "";
                if (MCPHttpProtocol.AcceptsEventStream(accept))
                {
                    if (!CheckAuth(req))
                    {
                        WriteJson(resp, 200, "{\"error\":\"unauthorized\"}");
                        return;
                    }
                    HandleSseStream(ctx);
                    return;
                }

                WriteJson(req, resp, 405, "{\"error\":\"method_not_allowed\"}");
                return;
            }

            if (req.HttpMethod == "DELETE")
            {
                WriteJson(req, resp, 405, "{\"error\":\"method_not_allowed\"}");
                return;
            }

            if (req.HttpMethod != "POST")
            {
                WriteJson(req, resp, 405, "{\"error\":\"method_not_allowed\"}");
                return;
            }

            string postAccept = req.Headers["Accept"] ?? "";
            if (MCPHttpProtocol.ShouldWarnAboutPostAcceptHeader(postAccept))
            {
                // Keep existing clients working while surfacing the Streamable HTTP requirement.
                AgentLogger.Warning(LogTag.MCP,
                    $"POST /mcp from {remote} sent non-compliant Accept header; continuing for compatibility. accept={safeAccept}");
            }

            // Body read (size capped)
            string body;
            try
            {
                body = ReadBody(req);
            }
            catch (Exception ex)
            {
                AgentLogger.Warning(LogTag.MCP,
                    $"Body read rejected from {remote} (declared len={req.ContentLength64}, ua={ua}): {ex.Message}");
                WriteJson(resp, 413, "{\"error\":\"" + JsonEscapeInline(ex.Message) + "\"}");
                return;
            }

            JNode root;
            try
            {
                root = JNode.Parse(body);
            }
            catch (Exception ex)
            {
                string preview = SanitizeForLog(body, 120);
                AgentLogger.Warning(LogTag.MCP,
                    $"JSON-RPC parse error from {remote} (len={body?.Length ?? 0}, ua={ua}): {ex.Message} | head={preview}");
                WriteJsonRpcError(resp, JNode.NullNode, -32700, "Parse error", ex.Message);
                return;
            }

            TraceLog($"  body: {(body.Length > 400 ? body.Substring(0, 400) + "..." : body)}");

            if (root == null || root.Type != JNode.JType.Object)
            {
                WriteJsonRpcError(resp, JNode.NullNode, -32600, "Invalid Request", "Root must be a JSON object.");
                return;
            }

            // Bearer token 認証。
            // 注: HTTP 401 を返すと Claude Code の MCP SDK は OAuth 2.1 discovery flow を
            // 発火させ、static Bearer header の設定を無視してしまう。よって HTTP 層では
            // 常に 200 を返し、認証失敗は JSON-RPC error として body で通知する。
            if (!CheckAuth(req))
            {
                JNode idNode = root["id"];
                // JSON-RPC method は client 提供の文字列なので、Warning (Unity Console 行き) に貼る前に sanitize。
                string rpcMethod = SanitizeForLog(root["method"].AsString, 80);
                // ヘッダ欠落 vs トークン不一致は切り分けられると調査が速い。
                // ただし Warning (Unity Console 行き) にはリーク源を増やしたくないので、詳細は Debug に流す。
                string authHeader = req.Headers["Authorization"];
                string authReason = string.IsNullOrEmpty(authHeader)
                    ? "no Authorization header"
                    : (!authHeader.StartsWith("Bearer ", StringComparison.Ordinal)
                        ? "non-Bearer scheme"
                        : "token mismatch");
                AgentLogger.Warning(LogTag.MCP, $"Unauthorized JSON-RPC request from {remote} (method={rpcMethod}, ua={ua})");
                AgentLogger.Debug(LogTag.MCP, $"Unauthorized reason={authReason} from {remote}");
                WriteJsonRpcError(resp, idNode, -32001, "Unauthorized",
                    "Missing or invalid Authorization header. Provide 'Authorization: Bearer <token>'.");
                return;
            }

            if (root["method"].AsString == "initialize")
                resp.Headers[MCPHttpProtocol.HeaderProtocolVersion] =
                    MCPHttpProtocol.NegotiateProtocolVersion(root["params"]);

            if (root["method"].Type == JNode.JType.Null)
            {
                bool hasResult = root.Has("result");
                bool hasError = root.Has("error");
                if (hasResult || hasError)
                {
                    if (!root.Has("id") || (hasResult && hasError))
                    {
                        WriteJsonRpcError(resp, JNode.NullNode, -32600, "Invalid Request",
                            "JSON-RPC response must include id and exactly one of result or error.");
                        return;
                    }

                    AgentLogger.Debug(LogTag.MCP, "JSON-RPC response received over Streamable HTTP; returning 202.");
                    resp.StatusCode = 202;
                    resp.ContentLength64 = 0;
                    resp.OutputStream.Close();
                    return;
                }
            }

            DispatchJsonRpc(resp, root);
        }

        void DispatchJsonRpc(HttpListenerResponse resp, JNode root)
        {
            JNode idNode = root["id"];
            string method = root["method"].AsString ?? "";
            JNode paramsNode = root["params"];
            TraceLog($"  dispatch method={method} id={(idNode?.ToJson() ?? "null")}");

            if (string.IsNullOrEmpty(method))
            {
                WriteJsonRpcError(resp, idNode, -32600, "Invalid Request", "Missing method.");
                return;
            }

            // Notifications (no response expected)
            if ((idNode == null || idNode.Type == JNode.JType.Null) || method.StartsWith("notifications/"))
            {
                AgentLogger.Debug(LogTag.MCP, $"notification received method={method} paramsBytes={(paramsNode?.ToJson().Length ?? 0)}");
                resp.StatusCode = 202;
                resp.ContentLength64 = 0;
                resp.OutputStream.Close();
                return;
            }

            try
            {
                switch (method)
                {
                    case "initialize":
                        WriteJsonRpcResult(resp, idNode, Handlers.HandleInitialize(paramsNode));
                        return;
                    case "ping":
                        WriteJsonRpcResult(resp, idNode, JNode.Obj());
                        return;
                    case "tools/list":
                        WriteJsonRpcResult(resp, idNode, Handlers.HandleToolsList(paramsNode));
                        return;
                    case "prompts/list":
                        WriteJsonRpcResult(resp, idNode, JNode.Obj(("prompts", JNode.Arr())));
                        return;
                    case "resources/list":
                        WriteJsonRpcResult(resp, idNode, JNode.Obj(("resources", JNode.Arr())));
                        return;
                    case "resources/templates/list":
                        WriteJsonRpcResult(resp, idNode, JNode.Obj(("resourceTemplates", JNode.Arr())));
                        return;
                    case "tools/call":
                    {
                        string toolName = paramsNode["name"].AsString ?? "";
                        JNode args = paramsNode["arguments"];
                        string targetName = MCPToolFailure.Target(toolName, args);
                        string argsJson = (args ?? JNode.Obj()).ToJson();

                        // GetEditorState / AnswerModalDialog はここで答える。メインスレッドが詰まって
                        // いる理由を報告し、それを解くためのツールなので、キューに積むと報告対象と
                        // 同じ運命をたどる。UI イベント (RaiseCallStart/Finish) は発火しない —
                        // リスナースレッドから UI Toolkit を触るとエディタごと壊れるため、意図的に
                        // GUI ログには載せない。対象の一覧は ListenerThreadTools が持つ (Bridge と共通)。
                        // このリクエストは既に ThreadPool 上なので、待つ処理 (GetVRChatBuildTestResult
                        // の waitSeconds) をここで実行しても他のリクエストは止まらない。
                        var fastWork = ListenerThreadTools.MatchResult(toolName, args, out string pagingError, out int pagingErrorCode, out var resultOptions);
                        if (pagingError != null)
                        {
                            WriteJsonRpcError(resp, idNode, pagingErrorCode, pagingError, null, targetName);
                            return;
                        }
                        if (fastWork != null)
                        {
                            ListenerThreadTools.Outcome outcome;
                            try { outcome = fastWork(); }
                            catch (Exception ex)
                            {
                                string detail = DeveloperMode.IsDevBuild ? ex.ToString() : ex.Message;
                                string reason = $"{targetName} failed: {ex.Message}";
                                outcome = new ListenerThreadTools.Outcome(ToolResultRequest.FormatError(targetName, reason, resultOptions),
                                    MCPToolFailure.Execution(targetName, reason, ToolResultRequest.FormatError(targetName + ".errorData", detail, resultOptions)));
                            }
                            TraceLog($"  tools/call fast-path tool={toolName} (off main thread)");
                            var fastContent = new List<JNode>
                            {
                                JNode.Obj(("type", JNode.Str("text")), ("text", JNode.Str(outcome.Text)))
                            };
                            // GetToolCallResult re-attaches the image of the call it reports (#37).
                            if (outcome.ImageBytes != null && outcome.ImageBytes.Length > 0)
                                fastContent.Add(JNode.Obj(
                                    ("type", JNode.Str("image")),
                                    ("data", JNode.Str(Convert.ToBase64String(outcome.ImageBytes))),
                                    ("mimeType", JNode.Str(outcome.ImageMimeType ?? "image/png"))));
                            WriteJsonRpcResult(resp, idNode, MCPToolFailure.Result(JNode.Arr(fastContent.ToArray()), outcome.Failure));
                            return;
                        }

                        // メインスレッドが詰まっているなら、キューに積んで 120 秒後に
                        // "Timeout" とだけ返すより、原因を今すぐ返すほうが遥かに有用。
                        if (MainThreadWatchdog.TryDescribeStall(MainThreadStallThresholdMs, out string stallMsg))
                        {
                            AgentLogger.Warning(LogTag.MCP, $"tools/call REJECTED (main thread stalled) tool={toolName}");
                            TraceLog($"  tools/call rejected tool={toolName} reason=main-thread-stalled");
                            // 拒否も「失敗した呼び出し」として残す。ここを記録しないと、モーダルで
                            // 数百件連続拒否されている最中だけ統計が空になり、成功率 100% に見えてしまう。
                            RecordStallRejection(toolName, argsJson.Length, stallMsg);
                            WriteJsonRpcError(resp, idNode, -32002, "Unity main thread blocked", stallMsg, targetName);
                            return;
                        }

                        // argsJson は既に組み立て済みなので、長さを渡して PendingCall 側の再シリアライズを省く。
                        var pending = new PendingCall(toolName, args ?? JNode.Obj(), argsJson.Length);
                        // Every queued call gets a callId and a ledger entry (#37), so a caller that
                        // stops waiting can still read the outcome with GetToolCallResult.
                        pending.AttachRecord(ToolCallLedger.Register(ToolCallLedger.NewCallId(), targetName, "inproc", argsJson.Length));
                        string callId = pending.CallId;
                        int qdepth;
                        EnqueueCall(pending);
                        lock (_queueLock) { qdepth = _pendingCalls.Count; }
                        var sw = Stopwatch.StartNew();
                        AgentLogger.Debug(LogTag.MCP, $"tools/call START tool={toolName} callId={callId} argsBytes={argsJson.Length} qdepth={qdepth}");
                        TraceLog($"  tools/call start tool={toolName} callId={callId} argsBytes={argsJson.Length} qdepth={qdepth}");

                        int detachSeconds = ToolResultRequest.DetachAfterSeconds(toolName, args);
                        int timeoutMs = CallTimeoutMs;
                        bool ok = pending.Wait(detachSeconds > 0 ? Math.Min(detachSeconds * 1000, timeoutMs) : timeoutMs);
                        sw.Stop();
                        if (!ok && detachSeconds > 0)
                        {
                            // The caller asked for an early reply. Only the reply is early: the call is
                            // neither cancelled nor dequeued, and its outcome goes to the ledger.
                            var detachedState = pending.StopWaiting(ToolCallLedger.StopReason.Detached, abortIfQueued: false);
                            if (!IsCompleted(detachedState))
                            {
                                string stateName = ToolCallLedger.StateName(pending.Record);
                                AgentLogger.Info(LogTag.MCP, $"tools/call DETACHED tool={toolName} callId={callId} state={stateName} after {sw.ElapsedMilliseconds}ms");
                                TraceLog($"  tools/call detached tool={toolName} callId={callId} state={stateName}");
                                WriteJsonRpcResult(resp, idNode, MCPToolFailure.Result(JNode.Arr(JNode.Obj(
                                    ("type", JNode.Str("text")),
                                    ("text", JNode.Str(ToolCallLedger.DescribeDetached(targetName, callId, stateName, detachSeconds, ClientWait.MaxSeconds))))), null));
                                return;
                            }
                            ok = pending.Wait(5000); // finished in the race: deliver the real result
                        }
                        if (!ok)
                        {
                            // Stop waiting, but abort only a call that has not started. A running call
                            // cannot be interrupted; it keeps running and its result is kept (#37).
                            var timeoutState = pending.StopWaiting(ToolCallLedger.StopReason.Timeout, abortIfQueued: true);
                            if (!IsCompleted(timeoutState) || !pending.Wait(5000))
                            {
                                string stateName = ToolCallLedger.StateName(pending.Record);
                                AgentLogger.Warning(LogTag.MCP, $"tools/call TIMEOUT tool={toolName} callId={callId} state={stateName} after {sw.ElapsedMilliseconds}ms (limit={timeoutMs}ms)");
                                WriteJsonRpcError(resp, idNode, -32001, "Timeout",
                                    ToolCallLedger.DescribeTimeout(targetName, $"{timeoutMs}ms", callId, stateName), targetName,
                                    callId: callId, callState: stateName);
                                return;
                            }
                        }

                        if (pending.Error != null && pending.ToolFailure == null)
                        {
                            AgentLogger.Warning(LogTag.MCP, $"tools/call ERROR tool={toolName} code={pending.ErrorCode} elapsed={sw.ElapsedMilliseconds}ms msg={pending.Error}");
                            WriteJsonRpcError(resp, idNode, pending.ErrorCode, pending.Error, pending.ErrorData, targetName, pending.ErrorReason);
                            return;
                        }

                        TotalCallsServed++;
                        string outcomeName = pending.ToolFailure == null ? "OK" : "TOOL_ERROR";
                        AgentLogger.Debug(LogTag.MCP,
                            $"tools/call {outcomeName} tool={toolName} elapsed={sw.ElapsedMilliseconds}ms textBytes={(pending.ResultText?.Length ?? pending.Error?.Length ?? 0)} imgBytes={(pending.ImageBytes?.Length ?? 0)} served={TotalCallsServed}");

                        var contentNodes = new List<JNode>
                        {
                            JNode.Obj(
                                ("type", JNode.Str("text")),
                                ("text", JNode.Str(pending.ResultText ?? pending.Error ?? "")))
                        };
                        if (pending.ImageBytes != null && pending.ImageBytes.Length > 0)
                        {
                            contentNodes.Add(JNode.Obj(
                                ("type", JNode.Str("image")),
                                ("data", JNode.Str(Convert.ToBase64String(pending.ImageBytes))),
                                ("mimeType", JNode.Str(pending.ImageMimeType ?? "image/png"))));
                        }

                        var result = MCPToolFailure.Result(JNode.Arr(contentNodes.ToArray()), pending.ToolFailure);
                        WriteJsonRpcResult(resp, idNode, result);
                        return;
                    }
                    default:
                        WriteJsonRpcError(resp, idNode, -32601, "Method not found", method);
                        return;
                }
            }
            catch (Exception ex)
            {
                AgentLogger.Error(LogTag.MCP, $"MCP dispatch error: {ex}");
                string detail = DeveloperMode.IsDevBuild ? ex.ToString() : ex.Message;
                WriteJsonRpcError(resp, idNode, -32603, "Internal error", detail);
            }
        }

        // ─── SSE stream (GET /mcp) ───

        void HandleSseStream(HttpListenerContext ctx)
        {
            var resp = ctx.Response;
            string sseRemote = SanitizeForLog(ctx.Request.RemoteEndPoint?.ToString(), 64);
            string sseUa = SanitizeForLog(ctx.Request.UserAgent, 120);
            var sseSw = Stopwatch.StartNew();
            int keepaliveCount = 0;
            string closeReason = "server-stopped";

            AgentLogger.Debug(LogTag.MCP, $"SSE stream opened remote={sseRemote} ua={sseUa}");
            TraceLog($"  SSE stream opened remote={sseRemote}");
            try
            {
                resp.StatusCode = 200;
                resp.ContentType = "text/event-stream";
                resp.Headers["Cache-Control"] = "no-cache";
                resp.Headers["Connection"] = "keep-alive";
                resp.SendChunked = true;

                var output = resp.OutputStream;
                var keepalive = Encoding.UTF8.GetBytes(": keepalive\n\n");

                while (_running)
                {
                    try
                    {
                        output.Write(keepalive, 0, keepalive.Length);
                        output.Flush();
                        keepaliveCount++;
                    }
                    catch (Exception ex)
                    {
                        // Client disconnected
                        closeReason = $"client-disconnect ({ex.GetType().Name})";
                        break;
                    }
                    Thread.Sleep(15000);
                }
            }
            catch (Exception ex)
            {
                closeReason = $"exception ({ex.GetType().Name}: {ex.Message})";
                TraceLog($"  SSE error: {ex.Message}");
            }
            finally
            {
                sseSw.Stop();
                AgentLogger.Debug(LogTag.MCP,
                    $"SSE stream closed remote={sseRemote} duration={sseSw.ElapsedMilliseconds}ms keepalives={keepaliveCount} reason={closeReason}");
                TraceLog($"  SSE stream closed duration={sseSw.ElapsedMilliseconds}ms keepalives={keepaliveCount} reason={closeReason}");
                try { resp.OutputStream.Close(); } catch { }
                try { resp.Close(); } catch { }
            }
        }

        // ─── Main thread pump ───

        void RegisterPump()
        {
            if (_pumpRegistered) return;
            EditorApplication.update += PumpMainThread;
            _pumpRegistered = true;
        }

        void UnregisterPump()
        {
            if (!_pumpRegistered) return;
            EditorApplication.update -= PumpMainThread;
            _pumpRegistered = false;
        }

        void PumpMainThread()
        {
            ListenerThreadTools.RefreshReaderGateOnMainThread();
            // update が回っている = メインスレッドは生きている。キューが空でも必ず記録する。
            // GetEditorState はリスナースレッドで応答するため、Unity 側の状態もここで写し取る
            // (EditorApplication.* はメインスレッド専用で、詰まっている時ほど読めなくなる)。
            // Bridge 側の pump と同じ処理なので MainThreadWatchdog 側に集約してある。
            MainThreadWatchdog.NoteMainThreadTick();

            ShowPendingOAuthConsent();

            // 1 フレームで最大 N 件処理 (Editor UI を塞がないため)
            const int MaxPerFrame = 4;
            int processed = 0;
            while (processed < MaxPerFrame)
            {
                PendingCall call;
                lock (_queueLock)
                {
                    if (_pendingCalls.Count == 0) return;
                    call = _pendingCalls.Dequeue();
                }

                // Aborted while queued (timeout, server stop): it must not run. Marks the rest running.
                if (!call.TryBeginExecution())
                {
                    AgentLogger.Debug(LogTag.MCP, $"pump skipping cancelled call tool={call.ToolName} callId={call.CallId}");
                    processed++;
                    continue;
                }

                int remaining;
                lock (_queueLock) { remaining = _pendingCalls.Count; }
                TraceLog($"  pump dispatch tool={call.ToolName} remaining={remaining}");

                RaiseCallStart(call.ToolName, call.Arguments?.ToJson() ?? "{}");

                MainThreadWatchdog.NoteToolStart(call.ToolName);
                // 統計の所要時間は「実行に要した時間」に統一する。キュー待ちはここまでで、
                // 計測はこの行から始まる (Bridge 側の pump も同じ位置で印を付けている)。
                call.MarkExecutionStart();
                try
                {
                    Invoker.Invoke(call);
                }
                catch (Exception ex)
                {
                    AgentLogger.Error(LogTag.MCP, $"Invoker unhandled exception tool={call.ToolName}: {ex.Message}");
                    call.SetError($"Invoker exception: {ex.Message}", ex.ToString(), -32603);
                }
                finally
                {
                    MainThreadWatchdog.NoteToolFinish();
                }
                processed++;
            }
        }

        void EnqueueCall(PendingCall call)
        {
            lock (_queueLock)
            {
                _pendingCalls.Enqueue(call);
            }
        }

        /// <summary>
        /// メインスレッド停止 (モーダルダイアログ等) を理由にキューへ積まずに拒否した呼び出しを、
        /// 失敗 1 件として統計に記録する。InProc / Bridge の両方の拒否経路から呼ぶ。
        ///
        /// リスナースレッド・ブリッジ読み取りスレッドから呼ばれるため、
        /// <see cref="ToolCallStats.Record"/> 以外 (Unity API / UI イベント) には触れない。
        /// <see cref="PendingCall.SetError"/> を使わないのはそのため — あちらは
        /// <see cref="RaiseCallFinish"/> を同期発火し、UI Toolkit をワーカースレッドから触ってしまう。
        ///
        /// 所要時間は 0 (一度も実行していないため)。<see cref="ToolStatsRecord"/> に失敗理由の
        /// フィールドが無いので、統計上は「durationMs=0 かつ resultChars=拒否メッセージ長」の
        /// 失敗として残る。理由の文言そのものは -32002 のレスポンスと直前の警告ログに出る。
        /// </summary>
        internal static void RecordStallRejection(string toolName, int argChars, string stallMsg)
        {
            ToolCallStats.Record(toolName, ToolCallRoute.Mcp, false, 0.0,
                argChars, stallMsg?.Length ?? 0);
        }

        // ─── Helpers ───

        void HandleAuthorize(HttpListenerRequest req, HttpListenerResponse resp, string remote)
        {
            var qp = ParseQuery(req.Url.Query ?? "");
            qp.TryGetValue("redirect_uri", out string redirectUri);
            qp.TryGetValue("state", out string state);
            qp.TryGetValue("client_id", out string clientId);
            qp.TryGetValue("response_type", out string responseType);
            qp.TryGetValue("code_challenge", out string codeChallenge);
            qp.TryGetValue("code_challenge_method", out string codeChallengeMethod);

            if (!MCPLocalOAuth.IsAllowedRedirectUri(redirectUri))
            {
                // redirect_uri が使えないときは、そこへ戻さずにエラーを表示する (RFC 6749 4.1.2.1)。
                AgentLogger.Warning(LogTag.MCP, $"oauth authorize rejected: redirect_uri not allowed (remote={remote})");
                WriteJson(resp, 400, "{\"error\":\"invalid_request\",\"error_description\":\"redirect_uri must be a loopback http URL or an application scheme\"}");
                return;
            }

            if (!string.IsNullOrEmpty(responseType) && responseType != "code")
            {
                RedirectWithError(resp, redirectUri, state, "unsupported_response_type");
                return;
            }
            if (!MCPLocalOAuth.IsSupportedChallengeMethod(codeChallengeMethod))
            {
                RedirectWithError(resp, redirectUri, state, "invalid_request");
                return;
            }

            OAuthConsentRequest consent;
            lock (_consentLock)
            {
                if (_pendingConsent != null || DateTime.UtcNow < _consentDeniedUntilUtc)
                {
                    AgentLogger.Warning(LogTag.MCP, $"oauth authorize rejected: another request is pending or was just denied (remote={remote})");
                    RedirectWithError(resp, redirectUri, state, "temporarily_unavailable");
                    return;
                }
                consent = new OAuthConsentRequest
                {
                    ClientId = SanitizeForLog(clientId, 80),
                    RedirectUri = SanitizeForLog(redirectUri, 200),
                };
                _pendingConsent = consent;
            }

            MCPMainThreadWakeup.TrySignalTick(out _);
            bool answered = consent.Done.Wait(OAuthConsentTimeoutMs);

            lock (_consentLock)
            {
                if (ReferenceEquals(_pendingConsent, consent)) _pendingConsent = null;
                consent.Cancelled = !answered;
                if (!consent.Approved)
                    _consentDeniedUntilUtc = DateTime.UtcNow.AddSeconds(OAuthDeniedCooldownSeconds);
            }

            if (!consent.Approved)
            {
                AgentLogger.Warning(LogTag.MCP, answered
                    ? $"oauth authorize denied by user (remote={remote})"
                    : $"oauth authorize timed out waiting for the user (remote={remote})");
                RedirectWithError(resp, redirectUri, state, "access_denied");
                return;
            }

            string code = _oauth.IssueCode(redirectUri, codeChallenge, codeChallengeMethod);
            string sep = redirectUri.Contains("?") ? "&" : "?";
            string target = redirectUri + sep + "code=" + Uri.EscapeDataString(code);
            if (!string.IsNullOrEmpty(state))
                target += "&state=" + Uri.EscapeDataString(state);
            AgentLogger.Info(LogTag.MCP, $"oauth authorize approved by user (pkce={!string.IsNullOrEmpty(codeChallenge)}, remote={remote})");
            resp.StatusCode = 302;
            resp.Headers["Location"] = target;
            resp.ContentLength64 = 0;
            try { resp.OutputStream.Close(); } catch { }
        }

        void HandleToken(HttpListenerRequest req, HttpListenerResponse resp, string remote)
        {
            string body;
            try
            {
                body = ReadBody(req);
            }
            catch (Exception ex)
            {
                WriteJson(resp, 413, "{\"error\":\"" + JsonEscapeInline(ex.Message) + "\"}");
                return;
            }

            // application/x-www-form-urlencoded では空白が + になる。
            var form = ParseQuery((body ?? "").Replace('+', ' '));
            form.TryGetValue("grant_type", out string grantType);
            form.TryGetValue("code", out string code);
            form.TryGetValue("redirect_uri", out string redirectUri);
            form.TryGetValue("code_verifier", out string codeVerifier);

            if (grantType != "authorization_code")
            {
                // refresh_token は発行していない。クライアントには /authorize からやり直してもらう。
                AgentLogger.Debug(LogTag.MCP, $"oauth token rejected: unsupported grant_type (remote={remote})");
                WriteJson(resp, 400, "{\"error\":\"unsupported_grant_type\"}");
                return;
            }

            if (!_oauth.TryRedeem(code, redirectUri, codeVerifier, out string error))
            {
                AgentLogger.Warning(LogTag.MCP, $"oauth token rejected: {error} (remote={remote})");
                WriteJson(resp, 400, "{\"error\":\"" + error + "\"}");
                return;
            }

            string tok = _token ?? "";
            // セキュリティ: access_token の値自体はログに出さない (長さのみ)。
            AgentLogger.Debug(LogTag.MCP, $"oauth token issued (len={tok.Length}, expires={OAuthTokenExpiresInSeconds}) remote={remote}");
            string tokenMd = "{" +
                "\"access_token\":\"" + tok + "\"," +
                "\"token_type\":\"Bearer\"," +
                "\"expires_in\":" + OAuthTokenExpiresInSeconds + "," +
                "\"scope\":\"mcp\"" +
                "}";
            resp.Headers["Cache-Control"] = "no-store";
            WriteJson(resp, 200, tokenMd);
        }

        static void RedirectWithError(HttpListenerResponse resp, string redirectUri, string state, string error)
        {
            string sep = redirectUri.Contains("?") ? "&" : "?";
            string target = redirectUri + sep + "error=" + Uri.EscapeDataString(error);
            if (!string.IsNullOrEmpty(state))
                target += "&state=" + Uri.EscapeDataString(state);
            resp.StatusCode = 302;
            resp.Headers["Location"] = target;
            resp.ContentLength64 = 0;
            try { resp.OutputStream.Close(); } catch { }
        }

        /// <summary>
        /// /authorize が待っている確認を、メインスレッドで 1 件だけ出す。<see cref="PumpMainThread"/> から呼ぶ。
        /// </summary>
        void ShowPendingOAuthConsent()
        {
            OAuthConsentRequest consent = null;
            lock (_consentLock)
            {
                if (_pendingConsent != null && !_pendingConsent.Shown && !_pendingConsent.Cancelled)
                {
                    consent = _pendingConsent;
                    consent.Shown = true;
                }
            }
            if (consent == null) return;

            bool approved = false;
            try
            {
                string client = string.IsNullOrEmpty(consent.ClientId) ? "-" : consent.ClientId;
                approved = EditorUtility.DisplayDialog(
                    L10n.M("MCP クライアントの接続の確認"),
                    L10n.M("外部のアプリが、UnityAgent の MCP サーバーへの接続を求めています。許可すると、そのアプリは Unity を操作するツールを使えるようになります。\n\n心当たりがなければ「拒否」を選んでください。") +
                    "\n\nclient_id: " + client + "\nredirect_uri: " + consent.RedirectUri,
                    L10n.M("許可"),
                    L10n.M("拒否"));
            }
            catch (Exception ex)
            {
                AgentLogger.Warning(LogTag.MCP, $"oauth consent dialog failed: {ex.Message}");
            }
            consent.Approved = approved;
            consent.Done.Set();
        }

        bool CheckAuth(HttpListenerRequest req)
        {
            var header = req.Headers["Authorization"];
            if (string.IsNullOrEmpty(header)) return false;
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
            string supplied = header.Substring(7).Trim();
            return ConstantTimeEquals(supplied, _token);
        }

        static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null) return false;
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }

        /// <summary>
        /// ボディを読まずに応答を閉じると、Windows の http.sys は graceful close ではなく
        /// RST を送ることがある。クライアントには本来のステータス (400/403/405 や OAuth の 200/201)
        /// ではなく「接続が強制的に切断されました」に見えてしまうため、
        /// ボディを読まないパスでは応答前に読み捨てる。
        /// 読み捨て量は ReadBody と同じ上限で打ち切る (巨大ボディの読み込みを強制されないため)。
        /// 413 応答だけは意図的に読み捨てない — 上限超過を理由に拒否した直後に全量を読むのは本末転倒なため。
        /// </summary>
        static void DrainRequestBody(HttpListenerRequest req)
        {
            try
            {
                if (req == null || !req.HasEntityBody) return;

                var buf = new byte[4096];
                int total = 0;
                int read;
                while (total <= MaxRequestBodyBytes && (read = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                    total += read;
            }
            catch (Exception ex)
            {
                AgentLogger.Debug(LogTag.MCP, $"DrainRequestBody failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>ボディを読まずに応答を返すパス用。<see cref="DrainRequestBody"/> してから応答する。</summary>
        static void WriteJson(HttpListenerRequest req, HttpListenerResponse resp, int status, string json)
        {
            DrainRequestBody(req);
            WriteJson(resp, status, json);
        }

        static string ReadBody(HttpListenerRequest req)
        {
            using (var ms = new MemoryStream())
            {
                var buf = new byte[4096];
                int total = 0;
                int read;
                while ((read = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (total > MaxRequestBodyBytes)
                        throw new InvalidOperationException($"Request body exceeds {MaxRequestBodyBytes} bytes.");
                    ms.Write(buf, 0, read);
                }
                var enc = req.ContentEncoding ?? Encoding.UTF8;
                return enc.GetString(ms.ToArray());
            }
        }

        static void WriteJson(HttpListenerResponse resp, int status, string json)
        {
            try
            {
                resp.StatusCode = status;
                resp.ContentType = "application/json; charset=utf-8";
                var bytes = Encoding.UTF8.GetBytes(json);
                resp.ContentLength64 = bytes.Length;
                resp.OutputStream.Write(bytes, 0, bytes.Length);
                resp.OutputStream.Close();
            }
            catch (Exception ex)
            {
                AgentLogger.Debug(LogTag.MCP, $"WriteJson failed (status={status}, len={json?.Length ?? 0}): {ex.GetType().Name}: {ex.Message}");
            }
        }

        static void WriteJsonRpcResult(HttpListenerResponse resp, JNode id, JNode result)
        {
            var root = JNode.Obj(
                ("jsonrpc", JNode.Str("2.0")),
                ("id", id ?? JNode.NullNode),
                ("result", result ?? JNode.Obj())
            );
            string json = root.ToJson();
            TraceLog($"  response size={json.Length}");
            WriteJson(resp, 200, json);
        }

        /// <summary>A ledger state in which the call has an outcome to deliver (not aborted, not in flight).</summary>
        static bool IsCompleted(ToolCallLedger.CallState state)
            => state == ToolCallLedger.CallState.Succeeded || state == ToolCallLedger.CallState.Failed;

        static void WriteJsonRpcError(HttpListenerResponse resp, JNode id, int code, string message, string data, string tool = null, string reason = null,
                                      string callId = null, string callState = null)
        {
            reason ??= message;
            message = ToolResultRequest.FormatError("MCP.error", message ?? "Error", ToolResultRequest.Options.Default);
            data = ToolResultRequest.FormatError("MCP.errorData", data ?? "", ToolResultRequest.Options.Default);
            var errObj = JNode.Obj(
                ("code", JNode.Num(code)),
                ("message", JNode.Str(message ?? "Error")),
                ("data", string.IsNullOrEmpty(tool) ? JNode.Str(data ?? "")
                    : MCPToolFailure.WithCall(MCPToolFailure.Protocol(tool, code, reason, data), callId, callState))
            );
            var root = JNode.Obj(
                ("jsonrpc", JNode.Str("2.0")),
                ("id", id ?? JNode.NullNode),
                ("error", errObj)
            );
            // JSON-RPC: transport は 200 でも良いが、クライアントの可読性のためステータスは常に 200。
            WriteJson(resp, 200, root.ToJson());
        }

        static void TryWriteError(HttpListenerContext ctx, int status, string message)
        {
            try
            {
                WriteJson(ctx.Response, status, "{\"error\":\"" + JsonEscapeInline(message) + "\"}");
            }
            catch (Exception ex)
            {
                // レスポンス書き込みに失敗するケース: client disconnect / already closed stream。
                // これ自体は致命ではないが、無言で捨てると上流の 500 応答が届かない原因を追跡できないため残す。
                TraceLog($"  TryWriteError failed (status={status}): {ex.Message}");
            }
        }

        static Dictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return result;
            if (query[0] == '?') query = query.Substring(1);
            foreach (var pair in query.Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq < 0)
                {
                    result[Uri.UnescapeDataString(pair)] = "";
                }
                else
                {
                    string k = Uri.UnescapeDataString(pair.Substring(0, eq));
                    string v = Uri.UnescapeDataString(pair.Substring(eq + 1));
                    result[k] = v;
                }
            }
            return result;
        }

        // ─── Debug trace (temporary) ───
        static readonly object _traceLock = new object();
        static string _traceFilePath;

        static string TracePath
        {
            get
            {
                if (_traceFilePath == null)
                {
                    try
                    {
                        string projectRoot = System.IO.Directory.GetParent(UnityEngine.Application.dataPath).FullName;
                        _traceFilePath = System.IO.Path.Combine(projectRoot, "Temp", "UnityAgent-MCPServer.log");
                    }
                    catch
                    {
                        _traceFilePath = "";
                    }
                }
                return _traceFilePath;
            }
        }

        /// <summary>
        /// Low-level MCP trace sink. Prefer this over <see cref="AgentLogger.Debug"/> when you want the line
        /// to also be replayable from disk after a domain reload (e.g. HTTP request boundaries, JSON-RPC
        /// dispatch steps, SSE lifecycle). The dual-sink behavior:
        ///   1. Always routes to <see cref="AgentLogger.Debug"/> so it appears in AgentLogWindow under DebugMode.
        ///   2. Additionally appends to Temp/UnityAgent-MCPServer.log when DeveloperMode.IsDevBuild is true,
        ///      giving package developers an off-editor record that survives Unity restarts.
        /// For ordinary per-call observability, call AgentLogger.Debug/Info/Warning directly.
        /// </summary>
        internal static void TraceLog(string line)
        {
            // AgentLogWindow 用のインメモリバッファにも流す (DebugMode で可視化)。
            // 開発者モード (DLL 非配置) の場合のみ Temp/UnityAgent-MCPServer.log にも追記する。
            try { AgentLogger.Debug(LogTag.MCP, line); } catch { }

            if (!DeveloperMode.IsDevBuild) return;
            try
            {
                string path = TracePath;
                if (string.IsNullOrEmpty(path)) return;
                lock (_traceLock)
                {
                    System.IO.File.AppendAllText(path,
                        DateTime.Now.ToString("HH:mm:ss.fff") + " " + line + Environment.NewLine);
                }
            }
            catch { }
        }

        /// <summary>
        /// Log-safe sanitizer. Strips CR/LF/control chars that could be used to inject fake lines
        /// into the ring buffer or Unity Console, and truncates long values.
        /// Use this for any remote-controlled string (User-Agent, path, method, remote IP) before interpolating into a log message.
        /// </summary>
        internal static string SanitizeForLog(string s, int maxLen = 200)
        {
            if (string.IsNullOrEmpty(s)) return "-";
            int len = Math.Min(s.Length, maxLen);
            var sb = new StringBuilder(len);
            for (int i = 0; i < len; i++)
            {
                char c = s[i];
                if (c < 0x20 || c == 0x7F) sb.Append('?');
                else sb.Append(c);
            }
            if (s.Length > maxLen) sb.Append('…');
            return sb.ToString();
        }

        /// <summary>
        /// Heuristic: env var names that commonly hold secrets. Matches case-insensitively.
        /// </summary>
        internal static bool IsSecretKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            string u = key.ToUpperInvariant();
            return u.Contains("KEY")
                || u.Contains("TOKEN")
                || u.Contains("SECRET")
                || u.Contains("PASSWORD")
                || u.Contains("PASSWD")
                || u.Contains("CREDENTIAL")
                || u.Contains("API_KEY");
        }

        /// <summary>
        /// Mask a value when the key looks secret-bearing. Keeps length so diagnostics ("is it empty?") still works.
        /// </summary>
        internal static string MaskSecretValue(string key, string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            if (!IsSecretKey(key)) return value;
            return $"***(len={value.Length})";
        }

        static string JsonEscapeInline(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }

}
