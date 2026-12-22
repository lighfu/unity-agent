using System;
using System.Collections.Generic;

namespace AjisaiFlow.UnityAgent.Editor.Providers.BrowserBridge
{
    /// <summary>
    /// ブラウザー連携の WebSocket の開始要求 (HTTP Upgrade) を読み、受けてよい相手かを決める。
    /// Unity に依存しないので、Tests~ の単体テストからも呼べる。
    /// </summary>
    internal static class BrowserBridgeHandshake
    {
        /// <summary>Chrome ウェブストアで配布している UnityAgent の拡張機能の ID。</summary>
        public const string StoreExtensionId = "enifhlicgonefacopanegifncpipiaam";

        internal sealed class Request
        {
            public string Path;
            public string Token;
            public string WebSocketKey;
            public string Origin;
            public string Host;
        }

        /// <summary>
        /// HTTP の開始要求を読む。GET でない、Sec-WebSocket-Key がないなど、WebSocket の要求でなければ null。
        /// </summary>
        public static Request Parse(string rawRequest)
        {
            if (string.IsNullOrEmpty(rawRequest)) return null;
            var lines = rawRequest.Split('\n');
            string requestLine = lines[0].Trim();
            var parts = requestLine.Split(' ');
            if (parts.Length < 3 || parts[0] != "GET") return null;

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (line.Length == 0) break;
                int colon = line.IndexOf(':');
                if (colon <= 0) continue;
                string name = line.Substring(0, colon).Trim();
                // 同じヘッダーが 2 度来たら、どちらを使うか曖昧になるので要求ごと断る。
                if (headers.ContainsKey(name)) return null;
                headers[name] = line.Substring(colon + 1).Trim();
            }

            headers.TryGetValue("Sec-WebSocket-Key", out string key);
            if (string.IsNullOrEmpty(key)) return null;
            headers.TryGetValue("Origin", out string origin);
            headers.TryGetValue("Host", out string host);

            string target = parts[1];
            string path = target;
            string token = null;
            int q = target.IndexOf('?');
            if (q >= 0)
            {
                path = target.Substring(0, q);
                foreach (var pair in target.Substring(q + 1).Split('&'))
                {
                    int eq = pair.IndexOf('=');
                    if (eq <= 0) continue;
                    if (pair.Substring(0, eq) != "token") continue;
                    try { token = Uri.UnescapeDataString(pair.Substring(eq + 1)); }
                    catch (UriFormatException) { token = null; }
                }
            }

            return new Request { Path = path, Token = token, WebSocketKey = key, Origin = origin, Host = host };
        }

        /// <summary>
        /// Origin が UnityAgent の拡張機能 (chrome-extension://{ID}) か。
        /// Web ページから開いた WebSocket には、そのページの Origin が必ず付くので、ここで断れる。
        /// </summary>
        public static bool IsAllowedOrigin(string origin, IEnumerable<string> extraExtensionIds)
        {
            if (string.IsNullOrWhiteSpace(origin)) return false;
            const string prefix = "chrome-extension://";
            string o = origin.Trim();
            if (!o.StartsWith(prefix, StringComparison.Ordinal)) return false;
            string id = o.Substring(prefix.Length).TrimEnd('/');
            if (!IsValidExtensionId(id)) return false;
            if (id == StoreExtensionId) return true;
            if (extraExtensionIds == null) return false;
            foreach (var extra in extraExtensionIds)
            {
                if (string.Equals(id, (extra ?? "").Trim(), StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>Chrome の拡張機能 ID の形 (a〜p の 32 文字) か。</summary>
        public static bool IsValidExtensionId(string id)
        {
            if (id == null || id.Length != 32) return false;
            foreach (char c in id)
            {
                if (c < 'a' || c > 'p') return false;
            }
            return true;
        }

        /// <summary>設定の「追加で許可する拡張機能 ID」(カンマか空白区切り) を、形の正しいものだけにして返す。</summary>
        public static List<string> ParseExtensionIdList(string text)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return result;
            foreach (var raw in text.Split(new[] { ',', ' ', '\n', '\r', '\t', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string id = raw.Trim();
                if (IsValidExtensionId(id) && !result.Contains(id)) result.Add(id);
            }
            return result;
        }

        /// <summary>長さ以外で早く抜けない比較。どちらかが空なら false。</summary>
        public static bool TokenEquals(string supplied, string expected)
        {
            if (string.IsNullOrEmpty(supplied) || string.IsNullOrEmpty(expected)) return false;
            if (supplied.Length != expected.Length) return false;
            int diff = 0;
            for (int i = 0; i < supplied.Length; i++) diff |= supplied[i] ^ expected[i];
            return diff == 0;
        }
    }
}
