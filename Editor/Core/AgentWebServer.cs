using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Threading;

namespace AjisaiFlow.UnityAgent.Editor
{
    public class AgentWebStatus
    {
        public bool isProcessing;
        public string modelName;
        public int sessionTotalTokens;
        public int sessionInputTokens;
        public int sessionOutputTokens;
        public int lastPromptTokens;
        public int maxContextTokens;
        public string estimatedCost;
        public string currentTool;
    }

    public class WebMessage
    {
        public string text;
        public byte[] imageBytes;
        public string imageMimeType;
    }

    /// <summary>
    /// ブラウザーから会話を見たりメッセージを送ったりするための Web ダッシュボード。
    ///
    /// 同じ PC のブラウザーで開いたほかの Web ページから操作されないように、次の 4 つで守る。
    ///   - 起動ごとに無作為のアクセス トークンを作り、/api/* はトークンなしでは応答しない。
    ///     トークンは URL のフラグメント (#token=) で渡すので、サーバーのログや Referer に載らない。
    ///   - CORS のヘッダーは返さない。Origin が付いた要求は、同じオリジン (http://{Host}) のものだけ受ける。
    ///   - 既定では 127.0.0.1 だけで待ち受け、Host ヘッダーも 127.0.0.1 / localhost に限る (DNS リバインディング対策)。
    ///     LAN に出すのは、設定で明示的にオンにしたときだけ。
    ///   - POST は Content-Type が application/json のものだけ受ける (フォームからの送信を断る)。
    /// </summary>
    public class AgentWebServer
    {
        /// <summary>ダッシュボードの JavaScript がトークンを載せるヘッダー。</summary>
        internal const string TokenHeader = "X-UnityAgent-Token";

        // 画像を base64 で送るので大きめにする。
        private const int MaxRequestBodyBytes = 16 * 1024 * 1024;

        private HttpListener _listener;
        private Thread _listenerThread;
        private volatile bool _running;
        private readonly object _lock = new object();
        private string _cachedStatusJson = "{}";
        private string _cachedChatJson = "{\"messages\":[]}";
        private string _cachedHtml;
        private int _port;
        private bool _allowLan;
        private string _username;
        private string _password;
        private string _basicAuthToken;
        private string _accessToken;
        private string _urlHost = "127.0.0.1";
        private readonly Queue<WebMessage> _pendingMessages = new Queue<WebMessage>();
        private volatile bool _cachedIsProcessing;

        public bool IsRunning => _running;

        /// <summary>LAN からの接続を受けているか。</summary>
        public bool AllowsLan => _running && _allowLan;

        /// <summary>
        /// この PC のブラウザーで開く URL。トークンをフラグメントに入れてある。
        /// トークンを含むので、ログには出さない。
        /// </summary>
        public string DashboardUrl => _running ? $"http://{_urlHost}:{_port}/#token={_accessToken}" : "";

        /// <summary>トークンを除いた URL。ログや画面の表示に使う。</summary>
        public string DisplayUrl => _running ? $"http://{_urlHost}:{_port}/" : "";

        public void Start(int port, bool allowLan = false, string username = "", string password = "")
        {
            if (_running) return;

            _port = port;
            _allowLan = allowLan;
            _username = username ?? "";
            _password = password ?? "";
            _basicAuthToken = !string.IsNullOrEmpty(_username) && !string.IsNullOrEmpty(_password)
                ? Convert.ToBase64String(Encoding.UTF8.GetBytes(_username + ":" + _password))
                : null;
            _accessToken = GenerateAccessToken();
            _cachedHtml = GenerateHtml(port);

            // "localhost" は名前解決の結果しだいで全インターフェースに bind されることがある (Mono の HttpListener)。
            // IP アドレスで書けば必ずループバックだけになる。
            _urlHost = "127.0.0.1";
            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(allowLan ? $"http://+:{port}/" : $"http://127.0.0.1:{port}/");
                _listener.Start();
            }
            catch (HttpListenerException) when (!allowLan)
            {
                // http.sys を使う実行環境では、IP アドレスの登録に管理者権限が要ることがある。localhost で登録し直す。
                // その場合でも、Host ヘッダーの確認とアクセス トークンで守られる。
                try { _listener?.Close(); } catch { }
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _urlHost = "localhost";
                try
                {
                    _listener.Start();
                }
                catch
                {
                    try { _listener.Close(); } catch { }
                    _listener = null;
                    _accessToken = null;
                    throw;
                }
            }
            catch
            {
                try { _listener?.Close(); } catch { }
                _listener = null;
                _accessToken = null;
                throw;
            }

            _running = true;
            _listenerThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "AgentWebServer"
            };
            _listenerThread.Start();
        }

        public void Stop()
        {
            _running = false;
            try
            {
                _listener?.Stop();
                _listener?.Close();
            }
            catch (Exception ex)
            {
                AgentLogger.Debug(LogTag.WebServer, $"Listener stop/close threw on shutdown: {ex.GetType().Name}: {ex.Message}");
            }
            _listener = null;
            _listenerThread = null;
            // 次に起動するときは別のトークンにする。古い URL のタブからは使えなくなる。
            _accessToken = null;
        }

        public WebMessage DequeueMessage()
        {
            lock (_lock)
            {
                return _pendingMessages.Count > 0 ? _pendingMessages.Dequeue() : null;
            }
        }

        public void UpdateCache(AgentWebStatus status, List<ChatEntry> chatHistory)
        {
            var statusJson = BuildStatusJson(status);
            var chatJson = BuildChatJson(chatHistory);

            lock (_lock)
            {
                _cachedStatusJson = statusJson;
                _cachedChatJson = chatJson;
            }
            _cachedIsProcessing = status.isProcessing;
        }

        private void ListenLoop()
        {
            while (_running)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = _listener.GetContext();
                }
                catch (Exception)
                {
                    break;
                }

                try
                {
                    HandleRequest(ctx);
                }
                catch (Exception ex)
                {
                    AgentLogger.Error(LogTag.WebServer, $"HandleRequest failed: {ex.GetType().Name}: {ex.Message}");
                    try
                    {
                        ctx.Response.StatusCode = 500;
                        ctx.Response.OutputStream.Close();
                    }
                    catch (Exception closeEx)
                    {
                        AgentLogger.Debug(LogTag.WebServer, $"Failed to write 500 response: {closeEx.GetType().Name}");
                    }
                }
            }
        }

        private void HandleRequest(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var path = req.Url.AbsolutePath;
            var method = req.HttpMethod;

            // どの応答にも付ける。ほかのサイトの iframe に入れさせない、MIME を推測させない。
            ctx.Response.AddHeader("X-Content-Type-Options", "nosniff");
            ctx.Response.AddHeader("X-Frame-Options", "DENY");
            ctx.Response.AddHeader("Referrer-Policy", "no-referrer");
            ctx.Response.AddHeader("Cache-Control", "no-store");

            // DNS リバインディング対策: ループバックだけで待ち受けているときは、Host もループバックの名前に限る。
            if (!_allowLan && !WebDashboardRequestPolicy.IsLoopbackHost(req.Headers["Host"], _port))
            {
                WriteText(ctx, 421, "text/plain; charset=utf-8", "Misdirected Request");
                return;
            }

            // CORS は返さない。ほかのオリジンからの要求 (Origin が自分と違うもの、ブラウザーが cross-site と付けたもの) は断る。
            if (!WebDashboardRequestPolicy.IsSameOrigin(req.Headers["Origin"], req.Headers["Host"]) ||
                (path.StartsWith("/api/", StringComparison.Ordinal) &&
                 WebDashboardRequestPolicy.IsCrossSiteFetch(req.Headers["Sec-Fetch-Site"])))
            {
                WriteText(ctx, 403, "text/plain; charset=utf-8", "Forbidden");
                return;
            }

            // Basic Authentication (ユーザー名とパスワードを設定したときだけ。トークンに加えて求める)
            if (_basicAuthToken != null)
            {
                var authHeader = req.Headers["Authorization"];
                bool authenticated = false;
                if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Basic ", StringComparison.Ordinal))
                {
                    var token = authHeader.Substring(6).Trim();
                    authenticated = WebDashboardRequestPolicy.ConstantTimeEquals(token, _basicAuthToken);
                }
                if (!authenticated)
                {
                    ctx.Response.AddHeader("WWW-Authenticate", "Basic realm=\"Unity Agent\"");
                    WriteText(ctx, 401, "text/plain; charset=utf-8", "Unauthorized");
                    return;
                }
            }

            // HTML 自体には会話もトークンも入っていないので、トークンなしで返す。
            if (path == "/" || path == "/index.html")
            {
                if (method != "GET")
                {
                    WriteText(ctx, 405, "text/plain; charset=utf-8", "Method Not Allowed");
                    return;
                }
                WriteText(ctx, 200, "text/html; charset=utf-8", _cachedHtml);
                return;
            }

            if (!path.StartsWith("/api/", StringComparison.Ordinal))
            {
                WriteText(ctx, 404, "text/plain; charset=utf-8", "Not Found");
                return;
            }

            // /api/* は起動ごとのトークンが必須。
            if (!WebDashboardRequestPolicy.ConstantTimeEquals(req.Headers[TokenHeader], _accessToken))
            {
                WriteText(ctx, 401, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"unauthorized\"}");
                return;
            }

            switch (path)
            {
                case "/api/send":
                    if (method != "POST")
                    {
                        WriteText(ctx, 405, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"method_not_allowed\"}");
                        return;
                    }
                    if (!WebDashboardRequestPolicy.IsJsonContentType(req.ContentType))
                    {
                        WriteText(ctx, 415, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"unsupported_media_type\"}");
                        return;
                    }
                    HandleSendMessage(ctx);
                    return;

                case "/api/status":
                case "/api/chat":
                    if (method != "GET")
                    {
                        WriteText(ctx, 405, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"method_not_allowed\"}");
                        return;
                    }
                    string responseBody;
                    lock (_lock) { responseBody = path == "/api/status" ? _cachedStatusJson : _cachedChatJson; }
                    WriteText(ctx, 200, "application/json; charset=utf-8", responseBody);
                    return;

                default:
                    WriteText(ctx, 404, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"not_found\"}");
                    return;
            }
        }

        private static void WriteText(HttpListenerContext ctx, int status, string contentType, string text)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = contentType;
            var bytes = Encoding.UTF8.GetBytes(text ?? "");
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        private static string GenerateAccessToken()
        {
            var bytes = new byte[32];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private void HandleSendMessage(HttpListenerContext ctx)
        {
            if (ctx.Request.ContentLength64 > MaxRequestBodyBytes)
            {
                WriteText(ctx, 413, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"payload_too_large\"}");
                return;
            }

            string body;
            using (var ms = new System.IO.MemoryStream())
            {
                var buf = new byte[8192];
                int read;
                while ((read = ctx.Request.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + read > MaxRequestBodyBytes)
                    {
                        WriteText(ctx, 413, "application/json; charset=utf-8", "{\"ok\":false,\"error\":\"payload_too_large\"}");
                        return;
                    }
                    ms.Write(buf, 0, read);
                }
                body = Encoding.UTF8.GetString(ms.ToArray());
            }

            // Extract fields from JSON
            string message = ExtractJsonStringField(body, "message");
            string imageBase64 = ExtractJsonStringField(body, "imageBase64");
            string imageMimeType = ExtractJsonStringField(body, "imageMimeType");

            // Allow image-only messages (empty text with image is OK)
            bool hasText = !string.IsNullOrEmpty(message);
            bool hasImage = !string.IsNullOrEmpty(imageBase64);

            string responseBody;
            if (!hasText && !hasImage)
            {
                responseBody = "{\"ok\":false,\"error\":\"empty\"}";
            }
            else if (_cachedIsProcessing)
            {
                responseBody = "{\"ok\":false,\"error\":\"busy\"}";
            }
            else
            {
                var webMsg = new WebMessage { text = message ?? "" };

                if (hasImage)
                {
                    try
                    {
                        webMsg.imageBytes = Convert.FromBase64String(imageBase64);
                        webMsg.imageMimeType = !string.IsNullOrEmpty(imageMimeType) ? imageMimeType : "image/png";
                    }
                    catch (FormatException)
                    {
                        responseBody = "{\"ok\":false,\"error\":\"invalid_image\"}";
                        ctx.Response.ContentType = "application/json; charset=utf-8";
                        var errBytes = Encoding.UTF8.GetBytes(responseBody);
                        ctx.Response.ContentLength64 = errBytes.Length;
                        ctx.Response.OutputStream.Write(errBytes, 0, errBytes.Length);
                        ctx.Response.OutputStream.Close();
                        return;
                    }
                }

                lock (_lock)
                {
                    _pendingMessages.Enqueue(webMsg);
                }
                responseBody = "{\"ok\":true}";
            }

            ctx.Response.ContentType = "application/json; charset=utf-8";
            var bytes = Encoding.UTF8.GetBytes(responseBody);
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
            ctx.Response.OutputStream.Close();
        }

        private static string ExtractJsonStringField(string json, string field)
        {
            if (string.IsNullOrEmpty(json)) return null;
            string key = "\"" + field + "\"";
            int keyIdx = json.IndexOf(key);
            if (keyIdx < 0) return null;
            int colonIdx = json.IndexOf(':', keyIdx + key.Length);
            if (colonIdx < 0) return null;
            int startQuote = json.IndexOf('"', colonIdx + 1);
            if (startQuote < 0) return null;

            var sb = new StringBuilder();
            for (int i = startQuote + 1; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '\\' && i + 1 < json.Length)
                {
                    char next = json[i + 1];
                    if (next == '"') { sb.Append('"'); i++; }
                    else if (next == '\\') { sb.Append('\\'); i++; }
                    else if (next == 'n') { sb.Append('\n'); i++; }
                    else if (next == 'r') { sb.Append('\r'); i++; }
                    else if (next == 't') { sb.Append('\t'); i++; }
                    else { sb.Append(c); }
                }
                else if (c == '"')
                {
                    break;
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        private static string BuildStatusJson(AgentWebStatus s)
        {
            var sb = new StringBuilder(512);
            sb.Append('{');
            sb.Append("\"isProcessing\":").Append(s.isProcessing ? "true" : "false");
            sb.Append(",\"modelName\":").Append(JsonEscape(s.modelName ?? ""));
            sb.Append(",\"sessionTotalTokens\":").Append(s.sessionTotalTokens);
            sb.Append(",\"sessionInputTokens\":").Append(s.sessionInputTokens);
            sb.Append(",\"sessionOutputTokens\":").Append(s.sessionOutputTokens);
            sb.Append(",\"lastPromptTokens\":").Append(s.lastPromptTokens);
            sb.Append(",\"maxContextTokens\":").Append(s.maxContextTokens);
            sb.Append(",\"estimatedCost\":").Append(JsonEscape(s.estimatedCost ?? ""));
            sb.Append(",\"currentTool\":").Append(JsonEscape(s.currentTool ?? ""));
            sb.Append('}');
            return sb.ToString();
        }

        private static string BuildChatJson(List<ChatEntry> history)
        {
            var sb = new StringBuilder(4096);
            sb.Append("{\"messages\":[");

            if (history != null)
            {
                bool first = true;
                for (int i = 0; i < history.Count; i++)
                {
                    var entry = history[i];
                    if (!first) sb.Append(',');
                    first = false;

                    sb.Append('{');
                    sb.Append("\"type\":").Append(JsonEscape(entry.type.ToString()));
                    sb.Append(",\"text\":").Append(JsonEscape(entry.text ?? ""));
                    sb.Append(",\"timestamp\":").Append(JsonEscape(
                        entry.timestamp != default(DateTime) ? entry.timestamp.ToString("HH:mm") : ""));
                    sb.Append(",\"thinkingText\":").Append(
                        string.IsNullOrEmpty(entry.thinkingText) ? "null" : JsonEscape(entry.thinkingText));
                    sb.Append('}');
                }
            }

            sb.Append("]}");
            return sb.ToString();
        }

        private static string JsonEscape(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.AppendFormat("\\u{0:X4}", (int)c);
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string GenerateHtml(int port)
        {
            return @"<!DOCTYPE html>
<html lang=""ja"">
<head>
<meta charset=""utf-8"">
<meta name=""viewport"" content=""width=device-width, initial-scale=1"">
<title>UnityAgent Monitor</title>
<style>
* { margin: 0; padding: 0; box-sizing: border-box; }
body {
  background: #1a1a2e;
  color: #e0e0e0;
  font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif;
  height: 100vh;
  display: flex;
  flex-direction: column;
}

/* Status Bar */
.status-bar {
  background: #16213e;
  padding: 12px 20px;
  border-bottom: 1px solid #0f3460;
  display: flex;
  align-items: center;
  gap: 20px;
  flex-wrap: wrap;
}
.status-indicator {
  display: flex;
  align-items: center;
  gap: 8px;
  font-weight: 600;
}
.status-dot {
  width: 10px;
  height: 10px;
  border-radius: 50%;
  background: #555;
}
.status-dot.active {
  background: #00d26a;
  box-shadow: 0 0 8px #00d26a;
  animation: pulse 1.5s infinite;
}
@keyframes pulse {
  0%, 100% { opacity: 1; }
  50% { opacity: 0.5; }
}
.status-item {
  font-size: 13px;
  color: #a0a0c0;
}
.status-item .label { color: #7070a0; }
.status-item .value { color: #e0e0f0; font-weight: 500; }

/* Context Progress */
.context-bar-container {
  flex: 1;
  min-width: 200px;
  max-width: 400px;
}
.context-bar {
  height: 8px;
  background: #0f3460;
  border-radius: 4px;
  overflow: hidden;
}
.context-bar-fill {
  height: 100%;
  background: #4a9eff;
  border-radius: 4px;
  transition: width 0.5s ease;
}
.context-bar-fill.warning { background: #f0ad4e; }
.context-bar-fill.danger { background: #d9534f; }
.context-label {
  font-size: 11px;
  color: #7070a0;
  margin-top: 2px;
}

/* Current Tool */
.current-tool {
  background: #1a1a3e;
  padding: 6px 16px;
  font-size: 12px;
  color: #80a0c0;
  border-bottom: 1px solid #0f3460;
  font-family: 'Fira Code', 'Cascadia Code', monospace;
  display: none;
}
.current-tool.visible { display: block; }
.notice {
  display: none;
  padding: 6px 16px;
  font-size: 12px;
  background: #3e3a1a;
  color: #e0d090;
  border-bottom: 1px solid #605020;
}
.notice.error { background: #4a2a2a; color: #f0b0b0; border-bottom-color: #703030; }
.notice.visible { display: block; }

/* Chat Area */
.chat-area {
  flex: 1;
  overflow-y: auto;
  padding: 16px 20px;
}
.message {
  margin-bottom: 12px;
  max-width: 80%;
  animation: fadeIn 0.3s ease;
}
@keyframes fadeIn {
  from { opacity: 0; transform: translateY(8px); }
  to { opacity: 1; transform: translateY(0); }
}
.message.User {
  margin-left: auto;
}
.message.Agent {
  margin-right: auto;
}
.message.Info, .message.Error {
  margin: 4px auto;
  max-width: 90%;
}
.message.Choice {
  margin-right: auto;
}

.bubble {
  padding: 10px 14px;
  border-radius: 12px;
  font-size: 14px;
  line-height: 1.5;
  white-space: pre-wrap;
  word-break: break-word;
}
.User .bubble {
  background: #1a3a5c;
  color: #c0d8f0;
  border-bottom-right-radius: 4px;
}
.Agent .bubble {
  background: #2a2a3a;
  color: #d0d0d8;
  border-bottom-left-radius: 4px;
}
.Info .bubble {
  background: rgba(30, 60, 30, 0.4);
  color: #80b080;
  font-size: 12px;
  padding: 6px 12px;
  border-radius: 8px;
  cursor: pointer;
}
.Error .bubble {
  background: rgba(80, 30, 30, 0.5);
  color: #f0a0a0;
  font-size: 13px;
}
.Choice .bubble {
  background: #1a2a4c;
  color: #a0c0f0;
}

.msg-meta {
  font-size: 11px;
  color: #606080;
  margin-bottom: 2px;
  padding: 0 4px;
}
.User .msg-meta { text-align: right; }

.thinking-toggle {
  font-size: 12px;
  color: #7070a0;
  cursor: pointer;
  margin-bottom: 4px;
  padding: 0 4px;
}
.thinking-toggle:hover { color: #9090c0; }
.thinking-content {
  background: rgba(40, 40, 60, 0.5);
  color: #9090b0;
  font-size: 12px;
  font-style: italic;
  padding: 8px 12px;
  border-radius: 8px;
  margin-bottom: 4px;
  white-space: pre-wrap;
  display: none;
}
.thinking-content.open { display: block; }

/* Info group collapse */
.info-group {
  margin: 4px auto;
  max-width: 90%;
}
.info-group-toggle {
  font-size: 12px;
  color: #70a070;
  cursor: pointer;
  padding: 4px 8px;
  background: rgba(30, 50, 30, 0.3);
  border-radius: 6px;
  display: inline-block;
}
.info-group-toggle:hover { background: rgba(30, 50, 30, 0.5); }
.info-group-items { display: none; }
.info-group-items.open { display: block; }

/* Input Area */
.input-area {
  background: #16213e;
  padding: 10px 16px;
  border-top: 1px solid #0f3460;
}
.input-row {
  display: flex;
  gap: 8px;
  align-items: flex-end;
}
.input-left {
  flex: 1;
  display: flex;
  flex-direction: column;
  gap: 4px;
}
.input-left textarea {
  width: 100%;
  background: #1a1a2e;
  color: #e0e0e0;
  border: 1px solid #0f3460;
  border-radius: 8px;
  padding: 8px 12px;
  font-size: 14px;
  font-family: inherit;
  resize: none;
  min-height: 40px;
  max-height: 120px;
  outline: none;
}
.input-left textarea:focus {
  border-color: #4a9eff;
}
.input-left textarea:disabled {
  opacity: 0.5;
  cursor: not-allowed;
}
.input-buttons {
  display: flex;
  flex-direction: column;
  gap: 4px;
}
.input-buttons button {
  border: none;
  border-radius: 8px;
  padding: 8px 16px;
  font-size: 14px;
  cursor: pointer;
  white-space: nowrap;
  height: 36px;
}
.input-buttons button:disabled {
  background: #555;
  cursor: not-allowed;
}
#sendBtn {
  background: #4a9eff;
  color: #fff;
}
#sendBtn:hover:not(:disabled) { background: #3a8eef; }
#imgBtn {
  background: #3a3a5e;
  color: #a0a0c0;
  font-size: 18px;
  padding: 4px 16px;
}
#imgBtn:hover:not(:disabled) { background: #4a4a6e; }

/* Image preview */
.img-preview {
  display: none;
  align-items: center;
  gap: 8px;
  padding: 6px 0 2px 0;
}
.img-preview.visible { display: flex; }
.img-preview img {
  max-height: 60px;
  max-width: 120px;
  border-radius: 6px;
  border: 1px solid #0f3460;
  object-fit: contain;
}
.img-preview .img-name {
  font-size: 12px;
  color: #8080a0;
  flex: 1;
  overflow: hidden;
  text-overflow: ellipsis;
  white-space: nowrap;
}
.img-preview .img-remove {
  background: none;
  border: 1px solid #505070;
  color: #a0a0c0;
  border-radius: 50%;
  width: 22px;
  height: 22px;
  cursor: pointer;
  font-size: 12px;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 0;
}
.img-preview .img-remove:hover { background: #4a2a2a; color: #f08080; }
</style>
</head>
<body>

<div class=""status-bar"">
  <div class=""status-indicator"">
    <div class=""status-dot"" id=""statusDot""></div>
    <span id=""statusText"">接続中...</span>
  </div>
  <div class=""status-item"">
    <span class=""label"">Model: </span>
    <span class=""value"" id=""modelName"">-</span>
  </div>
  <div class=""context-bar-container"">
    <div class=""context-bar"">
      <div class=""context-bar-fill"" id=""contextFill""></div>
    </div>
    <div class=""context-label"" id=""contextLabel"">コンテキスト: - / -</div>
  </div>
  <div class=""status-item"">
    <span class=""label"">Tokens: </span>
    <span class=""value"" id=""totalTokens"">0</span>
  </div>
  <div class=""status-item"">
    <span class=""label"">Cost: </span>
    <span class=""value"" id=""costDisplay"">-</span>
  </div>
</div>

<div class=""notice error"" id=""authError"">このページのアクセス トークンが無効です。Unity の UnityAgent ウィンドウからダッシュボードを開き直してください。</div>
<div class=""current-tool"" id=""currentTool""></div>

<div class=""chat-area"" id=""chatArea""></div>

<div class=""input-area"">
  <div class=""img-preview"" id=""imgPreview"">
    <img id=""imgThumb"" src="""" alt=""preview"">
    <span class=""img-name"" id=""imgName""></span>
    <button class=""img-remove"" onclick=""removeImage()"" title=""削除"">&times;</button>
  </div>
  <div class=""input-row"">
    <div class=""input-left"">
      <textarea id=""msgInput"" rows=""1"" placeholder=""メッセージを入力... (Enter で送信、画像も添付可)""
        onkeydown=""if(event.key==='Enter'&&!event.shiftKey){event.preventDefault();sendMessage();}""
        onpaste=""handlePaste(event)""></textarea>
    </div>
    <div class=""input-buttons"">
      <button id=""sendBtn"" onclick=""sendMessage()"">送信</button>
      <button id=""imgBtn"" onclick=""document.getElementById('fileInput').click()"" title=""画像を添付"">&#128247;</button>
    </div>
  </div>
  <input type=""file"" id=""fileInput"" accept=""image/*"" style=""display:none"" onchange=""handleFileSelect(event)"">
</div>

<script>
const BASE = location.origin;
// 起動ごとのアクセス トークン。Unity から開いた URL の #token= で受け取り、
// タブを閉じるまで sessionStorage に置く。アドレスバーからは消す。
const TOKEN = (() => {
  const m = location.hash.match(/(?:^#|&)token=([A-Za-z0-9_-]+)/);
  if (m) {
    sessionStorage.setItem('unityAgentToken', m[1]);
    history.replaceState(null, '', location.pathname);
    return m[1];
  }
  return sessionStorage.getItem('unityAgentToken') || '';
})();
function apiFetch(path, options) {
  options = options || {};
  options.headers = Object.assign({}, options.headers || {}, { 'X-UnityAgent-Token': TOKEN });
  options.cache = 'no-store';
  return fetch(BASE + path, options).then(res => {
    if (res.status === 401) showAuthError();
    return res;
  });
}
function showAuthError() {
  const el = document.getElementById('authError');
  if (el) el.classList.add('visible');
}
let lastMessageCount = 0;
let autoScroll = true;

const chatArea = document.getElementById('chatArea');

chatArea.addEventListener('scroll', () => {
  const threshold = 50;
  autoScroll = (chatArea.scrollHeight - chatArea.scrollTop - chatArea.clientHeight) < threshold;
});

function formatTokens(n) {
  if (n >= 1000000) return (n / 1000000).toFixed(1) + 'M';
  if (n >= 1000) return (n / 1000).toFixed(1) + 'k';
  return n.toString();
}

function escapeHtml(s) {
  const d = document.createElement('div');
  d.textContent = s;
  return d.innerHTML;
}

async function fetchStatus() {
  try {
    const res = await apiFetch('/api/status');
    const s = await res.json();

    const dot = document.getElementById('statusDot');
    const text = document.getElementById('statusText');
    isProcessing = s.isProcessing;
    if (s.isProcessing) {
      dot.classList.add('active');
      text.textContent = '処理中';
    } else {
      dot.classList.remove('active');
      text.textContent = '待機中';
    }
    updateInputState();

    document.getElementById('modelName').textContent = s.modelName || '-';
    document.getElementById('totalTokens').textContent = formatTokens(s.sessionTotalTokens);
    document.getElementById('costDisplay').textContent = s.estimatedCost || '-';

    // Context bar
    const ratio = s.maxContextTokens > 0 ? s.lastPromptTokens / s.maxContextTokens : 0;
    const fill = document.getElementById('contextFill');
    fill.style.width = (Math.min(ratio, 1) * 100) + '%';
    fill.className = 'context-bar-fill' + (ratio >= 0.9 ? ' danger' : ratio >= 0.7 ? ' warning' : '');
    document.getElementById('contextLabel').textContent =
      'コンテキスト: ' + formatTokens(s.lastPromptTokens) + ' / ' + formatTokens(s.maxContextTokens);

    // Current tool
    const toolEl = document.getElementById('currentTool');
    if (s.isProcessing && s.currentTool) {
      toolEl.textContent = s.currentTool;
      toolEl.classList.add('visible');
    } else {
      toolEl.classList.remove('visible');
    }
  } catch (e) {}
}

async function fetchChat() {
  try {
    const res = await apiFetch('/api/chat');
    const data = await res.json();
    const messages = data.messages || [];

    if (messages.length === lastMessageCount) return;
    lastMessageCount = messages.length;

    // Group Info messages
    const groups = [];
    let i = 0;
    while (i < messages.length) {
      if (messages[i].type === 'Info') {
        const start = i;
        while (i < messages.length && messages[i].type === 'Info') i++;
        groups.push({ type: 'info-group', items: messages.slice(start, i) });
      } else {
        groups.push({ type: 'single', item: messages[i] });
        i++;
      }
    }

    let html = '';
    groups.forEach((g, gi) => {
      if (g.type === 'info-group' && g.items.length >= 2) {
        const isLast = gi === groups.length - 1 || (gi === groups.length - 2 && groups[groups.length - 1].type === 'single');
        html += '<div class=""info-group"">';
        html += '<div class=""info-group-toggle"" onclick=""this.nextElementSibling.classList.toggle(\'open\')"">';
        html += '\u25B6 ツール実行 (' + g.items.length + '件)</div>';
        html += '<div class=""info-group-items' + (isLast ? ' open' : '') + '"">';
        g.items.forEach(m => {
          html += renderMessage(m);
        });
        html += '</div></div>';
      } else if (g.type === 'info-group') {
        g.items.forEach(m => { html += renderMessage(m); });
      } else {
        html += renderMessage(g.item);
      }
    });

    chatArea.innerHTML = html;

    if (autoScroll) {
      chatArea.scrollTop = chatArea.scrollHeight;
    }
  } catch (e) {}
}

function renderMessage(m) {
  let html = '<div class=""message ' + escapeHtml(m.type) + '"">';

  // Meta (timestamp + role)
  const role = m.type === 'User' ? 'あなた' : m.type === 'Agent' ? 'Agent' : '';
  if (role) {
    html += '<div class=""msg-meta"">' + (m.timestamp || '') + ' ' + role + '</div>';
  }

  // Thinking
  if (m.thinkingText && m.type === 'Agent') {
    const id = 'think-' + Math.random().toString(36).substr(2, 6);
    html += '<div class=""thinking-toggle"" onclick=""document.getElementById(\'' + id + '\').classList.toggle(\'open\')"">\u2728 Thinking</div>';
    html += '<div class=""thinking-content"" id=""' + id + '"">' + escapeHtml(m.thinkingText) + '</div>';
  }

  // Bubble
  let text = m.text || '';
  if (m.type === 'User' && text.startsWith('You: ')) text = text.substring(5);

  // Info icons
  let prefix = '';
  if (m.type === 'Info') {
    if (text.startsWith('Executing Tool:')) prefix = '\u25B6 ';
    else if (text.startsWith('[Tool Result]')) prefix = '\u2714 ';
    else if (text.startsWith('[Tool Error]')) prefix = '\u26A0 ';
    else prefix = '\u2139 ';
  } else if (m.type === 'Error') {
    prefix = '\u26A0 ';
  }

  html += '<div class=""bubble"">' + prefix + escapeHtml(text) + '</div>';
  html += '</div>';
  return html;
}

let isProcessing = false;
let pendingImageBase64 = null;
let pendingImageMimeType = null;

function updateInputState() {
  const input = document.getElementById('msgInput');
  const btn = document.getElementById('sendBtn');
  const imgBtn = document.getElementById('imgBtn');
  input.disabled = isProcessing;
  btn.disabled = isProcessing;
  imgBtn.disabled = isProcessing;
}

function setImagePreview(base64, mimeType, name) {
  pendingImageBase64 = base64;
  pendingImageMimeType = mimeType;
  const preview = document.getElementById('imgPreview');
  document.getElementById('imgThumb').src = 'data:' + mimeType + ';base64,' + base64;
  document.getElementById('imgName').textContent = name || 'image';
  preview.classList.add('visible');
}

function removeImage() {
  pendingImageBase64 = null;
  pendingImageMimeType = null;
  document.getElementById('imgPreview').classList.remove('visible');
  document.getElementById('fileInput').value = '';
}

function handleFileSelect(e) {
  const file = e.target.files[0];
  if (!file || !file.type.startsWith('image/')) return;
  readImageFile(file);
}

function handlePaste(e) {
  const items = e.clipboardData && e.clipboardData.items;
  if (!items) return;
  for (let i = 0; i < items.length; i++) {
    if (items[i].type.startsWith('image/')) {
      e.preventDefault();
      readImageFile(items[i].getAsFile());
      return;
    }
  }
}

function readImageFile(file) {
  const reader = new FileReader();
  reader.onload = function() {
    const dataUrl = reader.result;
    const commaIdx = dataUrl.indexOf(',');
    const base64 = dataUrl.substring(commaIdx + 1);
    const mime = file.type || 'image/png';
    setImagePreview(base64, mime, file.name);
  };
  reader.readAsDataURL(file);
}

async function sendMessage() {
  const input = document.getElementById('msgInput');
  const msg = input.value.trim();
  const hasImage = !!pendingImageBase64;
  if ((!msg && !hasImage) || isProcessing) return;

  const btn = document.getElementById('sendBtn');
  input.disabled = true;
  btn.disabled = true;

  const payload = { message: msg };
  if (hasImage) {
    payload.imageBase64 = pendingImageBase64;
    payload.imageMimeType = pendingImageMimeType;
  }

  try {
    const res = await apiFetch('/api/send', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    const data = await res.json();
    if (data.ok) {
      input.value = '';
      removeImage();
    }
  } catch (e) {}

  updateInputState();
}

// Poll every 3 seconds
fetchStatus();
fetchChat();
setInterval(fetchStatus, 3000);
setInterval(fetchChat, 3000);
</script>
</body>
</html>";
        }
    }
}
