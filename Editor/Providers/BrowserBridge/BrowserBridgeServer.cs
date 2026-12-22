using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace AjisaiFlow.UnityAgent.Editor.Providers.BrowserBridge
{
    /// <summary>
    /// RFC 6455 WebSocket サーバー（TcpListener ベース）。
    /// 単一クライアント接続を管理し、JSON メッセージの送受信を行う。
    ///
    /// 同じ PC のブラウザーで開いたほかの Web ページが拡張機能になりすまさないように、次の 2 つで守る。
    ///   - Origin が UnityAgent の拡張機能 (chrome-extension://{ID}) でない接続は、開始要求の段階で断る。
    ///   - 初めての拡張機能は、Unity の画面で利用者が許可したときだけ受け、ペアリング用のトークンを渡す。
    ///     次からはそのトークンを持ってきた接続だけを、確認なしで受ける。
    /// </summary>
    internal class BrowserBridgeServer
    {
        /// <summary>開始要求を待つ上限。つないだまま何も送らない相手で待ち受けが詰まらないようにする。</summary>
        private const int HandshakeTimeoutMs = 5000;
        /// <summary>利用者がペアリングの確認に答えるのを待つ上限。</summary>
        private const int PairingTimeoutMs = 120_000;

        private TcpListener _listener;
        private TcpListener _listener6; // IPv6
        private Thread _listenThread;
        private Thread _listenThread6; // IPv6
        private Thread _clientThread;
        private volatile bool _running;
        private TcpClient _client;
        private NetworkStream _clientStream;
        private readonly object _lock = new object();
        private readonly Queue<string> _sendQueue = new Queue<string>();
        private int _port;

        // ペアリング。設定 (EditorPrefs) はメインスレッドでしか読み書きできないので、Start で写し取る。
        private volatile string _pairingToken;
        private List<string> _extraExtensionIds = new List<string>();
        private readonly object _pairingLock = new object();
        private PairingRequest _pendingPairing;
        // この起動のあいだに利用者が答えた結果。古い拡張機能 (トークンを保存しない版) を毎回確認しないため。
        private volatile bool _approvedThisRun;
        private volatile bool _deniedThisRun;
        private bool _pumpRegistered;

        private sealed class PairingRequest
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public volatile bool Approved;
            public volatile bool Shown;
            public volatile bool Cancelled;
            public string Token;
        }

        public bool IsRunning => _running;

        public void Start(int port)
        {
            if (_running) return;
            _port = port;
            _pairingToken = BrowserBridgeServerManager.LoadPairingToken();
            _extraExtensionIds = BrowserBridgeHandshake.ParseExtensionIdList(BrowserBridgeServerManager.ExtraExtensionIds);
            _approvedThisRun = false;
            _deniedThisRun = false;
            _running = true;

            // IPv4 listener (127.0.0.1)
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                _listener.Start();
            }
            catch (Exception ex)
            {
                AgentLogger.Warning(LogTag.WebServer, $"IPv4 listener failed: {ex.Message}");
                _listener = null;
            }

            // IPv6 listener (::1) — Windows ではブラウザが localhost を ::1 で解決することが多い
            try
            {
                _listener6 = new TcpListener(IPAddress.IPv6Loopback, port);
                _listener6.Start();
            }
            catch (Exception ex)
            {
                AgentLogger.Warning(LogTag.WebServer, $"IPv6 listener failed: {ex.Message}");
                _listener6 = null;
            }

            if (_listener == null && _listener6 == null)
            {
                AgentLogger.Error(LogTag.WebServer, $"Failed to start on port {port}");
                _running = false;
                return;
            }

            if (_listener != null)
            {
                _listenThread = new Thread(() => ListenLoop(_listener))
                {
                    IsBackground = true,
                    Name = "BrowserBridgeServer_Listen_v4"
                };
                _listenThread.Start();
            }

            if (_listener6 != null)
            {
                _listenThread6 = new Thread(() => ListenLoop(_listener6))
                {
                    IsBackground = true,
                    Name = "BrowserBridgeServer_Listen_v6"
                };
                _listenThread6.Start();
            }

            if (!_pumpRegistered)
            {
                EditorApplication.update += PumpMainThread;
                _pumpRegistered = true;
            }

            AgentLogger.Info(LogTag.WebServer, $"Started on port {port} (v4={_listener != null}, v6={_listener6 != null}, paired={!string.IsNullOrEmpty(_pairingToken)})");
        }

        public void Stop()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
            try { _listener6?.Stop(); } catch { }
            lock (_lock)
            {
                try { _client?.Close(); } catch { }
                _client = null;
                _clientStream = null;
                _sendQueue.Clear();
            }
            _listener = null;
            _listener6 = null;
            _listenThread = null;
            _listenThread6 = null;
            _clientThread = null;
            lock (_pairingLock)
            {
                if (_pendingPairing != null)
                {
                    _pendingPairing.Cancelled = true;
                    _pendingPairing.Done.Set();
                    _pendingPairing = null;
                }
            }
            if (_pumpRegistered)
            {
                EditorApplication.update -= PumpMainThread;
                _pumpRegistered = false;
            }
            BrowserBridgeState.SetConnected(false);
            AgentLogger.Info(LogTag.WebServer, "Stopped");
        }

        public void Send(string json)
        {
            lock (_lock)
            {
                _sendQueue.Enqueue(json);
            }
        }

        private void ListenLoop(TcpListener listener)
        {
            while (_running)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch
                {
                    break;
                }

                // いまの接続は、新しい接続が開始要求と確認を通るまで切らない。
                // (確かめる前に切ると、どの Web ページからでも拡張機能の接続を落とせてしまう)
                var thread = new Thread(() => HandleClient(client))
                {
                    IsBackground = true,
                    Name = "BrowserBridgeServer_Client"
                };
                thread.Start();
            }
        }

        private void HandleClient(TcpClient client)
        {
            bool adopted = false;
            try
            {
                var stream = client.GetStream();

                // WebSocket handshake (Origin とペアリングの確認を含む)
                if (!PerformHandshake(stream))
                {
                    client.Close();
                    return;
                }

                lock (_lock)
                {
                    if (!_running)
                    {
                        client.Close();
                        return;
                    }
                    // Close any existing client
                    if (_client != null && _client != client)
                    {
                        try { _client.Close(); } catch { }
                    }
                    _client = client;
                    _clientStream = stream;
                    _clientThread = Thread.CurrentThread;
                    adopted = true;
                }

                BrowserBridgeState.SetConnected(true);
                AgentLogger.Info(LogTag.WebServer, "Client connected (WebSocket handshake complete)");

                // Read/write loop
                while (_running && client.Connected && IsCurrentClient(client))
                {
                    // Send queued messages
                    FlushSendQueue(stream);

                    // Check for incoming data
                    if (stream.DataAvailable)
                    {
                        string message = ReadFrame(stream);
                        if (message == null)
                        {
                            // Connection closed or error
                            break;
                        }
                        if (message.Length > 0)
                        {
                            HandleMessage(message);
                        }
                    }

                    Thread.Sleep(16); // ~60Hz
                }
            }
            catch (Exception ex)
            {
                AgentLogger.Info(LogTag.WebServer, $"Client disconnected: {ex.Message}");
            }
            finally
            {
                // 新しい接続に置き換わったあとは、そちらの接続状態を消さない。
                if (adopted)
                {
                    bool wasCurrent;
                    lock (_lock)
                    {
                        wasCurrent = _client == client;
                        if (wasCurrent)
                        {
                            _client = null;
                            _clientStream = null;
                        }
                    }
                    if (wasCurrent) BrowserBridgeState.SetConnected(false);
                }
                try { client.Close(); } catch { }
            }
        }

        private bool IsCurrentClient(TcpClient client)
        {
            lock (_lock) return _client == client;
        }

        private bool PerformHandshake(NetworkStream stream)
        {
            // Read HTTP request
            stream.ReadTimeout = HandshakeTimeoutMs;
            var buffer = new byte[4096];
            int bytesRead;
            try
            {
                bytesRead = stream.Read(buffer, 0, buffer.Length);
            }
            catch (IOException)
            {
                return false;
            }
            stream.ReadTimeout = Timeout.Infinite;
            if (bytesRead == 0) return false;

            var request = BrowserBridgeHandshake.Parse(Encoding.UTF8.GetString(buffer, 0, bytesRead));
            if (request == null)
            {
                WriteHttpError(stream, "400 Bad Request");
                return false;
            }

            if (!WebDashboardRequestPolicy.IsLoopbackHost(request.Host, _port))
            {
                AgentLogger.Warning(LogTag.WebServer, "Rejected a connection with a non-loopback Host header");
                WriteHttpError(stream, "403 Forbidden");
                return false;
            }

            if (!BrowserBridgeHandshake.IsAllowedOrigin(request.Origin, _extraExtensionIds))
            {
                AgentLogger.Warning(LogTag.WebServer,
                    "Rejected a connection that did not come from the UnityAgent browser extension (Origin=" +
                    MCP.AgentMCPServer.SanitizeForLog(request.Origin, 120) + ")");
                WriteHttpError(stream, "403 Forbidden");
                return false;
            }

            bool paired = BrowserBridgeHandshake.TokenEquals(request.Token, _pairingToken);
            if (!paired && _deniedThisRun)
            {
                WriteHttpError(stream, "403 Forbidden");
                return false;
            }

            // Compute accept key
            string acceptKey = ComputeAcceptKey(request.WebSocketKey);

            // Send handshake response
            string response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Accept: " + acceptKey + "\r\n" +
                "\r\n";

            byte[] responseBytes = Encoding.UTF8.GetBytes(response);
            stream.Write(responseBytes, 0, responseBytes.Length);
            stream.Flush();

            if (paired) return true;

            // ペアリングしていない拡張機能。利用者に確かめてから受ける。
            string token;
            if (_approvedThisRun && !string.IsNullOrEmpty(_pairingToken))
            {
                token = _pairingToken;
            }
            else
            {
                try { SendText(stream, "{\"type\":\"pairing_required\"}"); } catch { return false; }
                token = RequestPairingApproval();
                if (token == null)
                {
                    try { SendFrame(stream, 0x8, new byte[] { 0x03, 0xF0 }); } catch { } // 1008 Policy Violation
                    return false;
                }
            }

            // 拡張機能はこのトークンを保存し、次からは ws://127.0.0.1:{port}/?token=... で接続する。
            SendText(stream, "{\"type\":\"paired\",\"token\":\"" + token + "\"}");
            return true;
        }

        /// <summary>
        /// メインスレッドに確認を出してもらい、答えを待つ。許可されたらペアリング用のトークン、断られたら null。
        /// 確認は同時に 1 つだけ出す。
        /// </summary>
        private string RequestPairingApproval()
        {
            PairingRequest pairing;
            lock (_pairingLock)
            {
                if (_pendingPairing != null) return null;
                pairing = new PairingRequest();
                _pendingPairing = pairing;
            }

            MCP.MCPMainThreadWakeup.TrySignalTick(out _);
            bool answered = pairing.Done.Wait(PairingTimeoutMs);

            lock (_pairingLock)
            {
                if (ReferenceEquals(_pendingPairing, pairing)) _pendingPairing = null;
                if (!answered) pairing.Cancelled = true;
            }
            return answered && pairing.Approved && _running ? pairing.Token : null;
        }

        private void PumpMainThread()
        {
            PairingRequest pairing = null;
            lock (_pairingLock)
            {
                if (_pendingPairing != null && !_pendingPairing.Shown && !_pendingPairing.Cancelled)
                {
                    pairing = _pendingPairing;
                    pairing.Shown = true;
                }
            }
            if (pairing == null) return;

            bool approved = false;
            try
            {
                approved = EditorUtility.DisplayDialog(
                    L10n.M("ブラウザー連携の接続の確認"),
                    L10n.M("UnityAgent の Chrome 拡張機能が、Unity への接続を求めています。許可すると、拡張機能を入れたブラウザーの AI チャットに会話とツールの結果を送り、その応答でツールを使います。\n\n心当たりがなければ「拒否」を選んでください。"),
                    L10n.M("許可"),
                    L10n.M("拒否"));
            }
            catch (Exception ex)
            {
                AgentLogger.Warning(LogTag.WebServer, $"Pairing dialog failed: {ex.Message}");
            }

            if (approved)
            {
                pairing.Token = BrowserBridgeServerManager.EnsurePairingToken();
                _pairingToken = pairing.Token;
                _approvedThisRun = true;
            }
            else
            {
                // 断ったら、この起動のあいだはペアリングしていない接続を受けない (確認を出し続けないため)。
                _deniedThisRun = true;
                AgentLogger.Info(LogTag.WebServer, "Pairing with the browser extension was denied");
            }
            pairing.Approved = approved;
            pairing.Done.Set();
        }

        private static void WriteHttpError(NetworkStream stream, string status)
        {
            try
            {
                byte[] bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
            catch { }
        }

        private static string ComputeAcceptKey(string key)
        {
            string magic = key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            using (var sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.UTF8.GetBytes(magic));
                return Convert.ToBase64String(hash);
            }
        }

        private string ReadFrame(NetworkStream stream)
        {
            // Read first 2 bytes
            int b0 = stream.ReadByte();
            int b1 = stream.ReadByte();
            if (b0 < 0 || b1 < 0) return null;

            int opcode = b0 & 0x0F;
            bool masked = (b1 & 0x80) != 0;
            long payloadLen = b1 & 0x7F;

            if (payloadLen == 126)
            {
                int hi = stream.ReadByte();
                int lo = stream.ReadByte();
                if (hi < 0 || lo < 0) return null;
                payloadLen = (hi << 8) | lo;
            }
            else if (payloadLen == 127)
            {
                var lenBytes = new byte[8];
                ReadExact(stream, lenBytes, 8);
                payloadLen = 0;
                for (int i = 0; i < 8; i++)
                    payloadLen = (payloadLen << 8) | lenBytes[i];
            }

            byte[] maskKey = null;
            if (masked)
            {
                maskKey = new byte[4];
                ReadExact(stream, maskKey, 4);
            }

            var payload = new byte[payloadLen];
            if (payloadLen > 0)
                ReadExact(stream, payload, (int)payloadLen);

            if (masked && maskKey != null)
            {
                for (int i = 0; i < payload.Length; i++)
                    payload[i] ^= maskKey[i % 4];
            }

            switch (opcode)
            {
                case 0x1: // Text frame
                    return Encoding.UTF8.GetString(payload);

                case 0x8: // Close
                    // Send close frame back
                    try { SendFrame(stream, 0x8, new byte[0]); } catch { }
                    return null;

                case 0x9: // Ping → send Pong
                    try { SendFrame(stream, 0xA, payload); } catch { }
                    return "";

                case 0xA: // Pong
                    return "";

                default:
                    return "";
            }
        }

        private static void ReadExact(NetworkStream stream, byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = stream.Read(buffer, offset, count - offset);
                if (read <= 0) throw new IOException("Connection closed during read");
                offset += read;
            }
        }

        private void SendFrame(NetworkStream stream, int opcode, byte[] payload)
        {
            // Server frames are unmasked
            int headerLen = 2;
            if (payload.Length >= 126 && payload.Length <= 65535) headerLen += 2;
            else if (payload.Length > 65535) headerLen += 8;

            var frame = new byte[headerLen + payload.Length];
            frame[0] = (byte)(0x80 | opcode); // FIN + opcode

            if (payload.Length < 126)
            {
                frame[1] = (byte)payload.Length;
            }
            else if (payload.Length <= 65535)
            {
                frame[1] = 126;
                frame[2] = (byte)(payload.Length >> 8);
                frame[3] = (byte)(payload.Length & 0xFF);
            }
            else
            {
                frame[1] = 127;
                long len = payload.Length;
                for (int i = 7; i >= 0; i--)
                {
                    frame[2 + (7 - i)] = (byte)(len >> (i * 8));
                }
            }

            Buffer.BlockCopy(payload, 0, frame, headerLen, payload.Length);
            stream.Write(frame, 0, frame.Length);
            stream.Flush();
        }

        private void SendText(NetworkStream stream, string text)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            SendFrame(stream, 0x1, payload);
        }

        private void FlushSendQueue(NetworkStream stream)
        {
            while (true)
            {
                string msg;
                lock (_lock)
                {
                    if (_sendQueue.Count == 0) break;
                    msg = _sendQueue.Dequeue();
                }
                try
                {
                    SendText(stream, msg);
                }
                catch (Exception ex)
                {
                    AgentLogger.Warning(LogTag.WebServer, $"Send failed: {ex.Message}");
                    break;
                }
            }
        }

        private void HandleMessage(string json)
        {
            string type = BrowserBridgeProtocol.GetMessageType(json);
            if (type == null) return;

            string id = BrowserBridgeProtocol.GetField(json, "id");

            switch (type)
            {
                case "ready":
                    var siteUrl = BrowserBridgeProtocol.GetField(json, "geminiUrl");
                    BrowserBridgeState.SetSiteUrl(siteUrl);
                    AgentLogger.Info(LogTag.WebServer, "Extension ready: " + siteUrl);
                    break;

                case "partial":
                    if (id != null)
                        BrowserBridgeState.OnPartial(id, BrowserBridgeProtocol.GetField(json, "text") ?? "");
                    break;

                case "complete":
                    if (id != null)
                        BrowserBridgeState.OnComplete(id, BrowserBridgeProtocol.GetField(json, "text") ?? "");
                    break;

                case "error":
                    if (id != null)
                        BrowserBridgeState.OnError(id, BrowserBridgeProtocol.GetField(json, "message") ?? "Unknown error");
                    break;

                case "pong":
                    break;
            }
        }
    }

    /// <summary>
    /// BrowserBridgeServer のシングルトン管理。
    /// </summary>
    [InitializeOnLoad]
    internal static class BrowserBridgeServerManager
    {
        // 拡張機能は PC に 1 つなので、ペアリングはプロジェクトごとではなく PC ごとに覚える。
        private const string PairingTokenKey = "UnityAgent_BrowserBridgePairingToken";
        private const string ExtraExtensionIdsKey = "UnityAgent_BrowserBridgeExtraExtensionIds";

        private static BrowserBridgeServer _server;

        static BrowserBridgeServerManager()
        {
            // スクリプトの再読み込みの前にソケットを閉じる。閉じないとポートが残り、次の起動で bind に失敗することがある。
            AssemblyReloadEvents.beforeAssemblyReload += Stop;
            EditorApplication.quitting += Stop;
        }

        public static BrowserBridgeServer Server => _server;
        public static bool IsRunning => _server != null && _server.IsRunning;

        public static void EnsureRunning(int port)
        {
            if (_server != null && _server.IsRunning) return;
            _server?.Stop();
            _server = new BrowserBridgeServer();
            _server.Start(port);
        }

        public static void Stop()
        {
            _server?.Stop();
            _server = null;
        }

        /// <summary>
        /// 開発中の拡張機能 (「パッケージ化されていない拡張機能を読み込む」で入れたもの) の ID。
        /// ウェブストア版とは ID が違うので、使うときだけ設定する。カンマ区切り。メインスレッド専用。
        /// </summary>
        public static string ExtraExtensionIds
        {
            get => EditorPrefs.GetString(ExtraExtensionIdsKey, "");
            set => EditorPrefs.SetString(ExtraExtensionIdsKey, value ?? "");
        }

        public static bool IsPaired => !string.IsNullOrEmpty(LoadPairingToken());

        internal static string LoadPairingToken() => EditorPrefs.GetString(PairingTokenKey, "");

        internal static string EnsurePairingToken()
        {
            string token = LoadPairingToken();
            if (!string.IsNullOrEmpty(token)) return token;
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            EditorPrefs.SetString(PairingTokenKey, token);
            return token;
        }

        /// <summary>
        /// ペアリングを解除する。次に拡張機能が接続したとき、もう一度確認を出す。
        /// 待ち受け中なら止める (いまの接続も切る)。
        /// </summary>
        public static void ResetPairing()
        {
            EditorPrefs.DeleteKey(PairingTokenKey);
            Stop();
        }
    }
}
