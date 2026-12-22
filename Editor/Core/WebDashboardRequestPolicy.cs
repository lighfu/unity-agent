using System;

namespace AjisaiFlow.UnityAgent.Editor
{
    /// <summary>
    /// Web ダッシュボード (<see cref="AgentWebServer"/>) が要求を受けるかどうかの判定。
    /// Unity に依存しないので、Tests~ の単体テストからも呼べる。
    /// </summary>
    internal static class WebDashboardRequestPolicy
    {
        /// <summary>
        /// Host ヘッダーがループバックの名前 (127.0.0.1 / localhost / [::1]) で、ポートが待ち受けと同じか。
        /// DNS リバインディングで、ほかのサイトの名前のまま 127.0.0.1 に届いた要求を断るのに使う。
        /// </summary>
        public static bool IsLoopbackHost(string hostHeader, int port)
        {
            if (string.IsNullOrWhiteSpace(hostHeader)) return false;
            string host = hostHeader.Trim();

            string name;
            string portText;
            if (host.StartsWith("[", StringComparison.Ordinal))
            {
                int close = host.IndexOf(']');
                if (close < 0) return false;
                name = host.Substring(0, close + 1);
                string rest = host.Substring(close + 1);
                if (rest.Length == 0) portText = "";
                else if (rest[0] == ':') portText = rest.Substring(1);
                else return false;
            }
            else
            {
                int colon = host.LastIndexOf(':');
                if (colon < 0) { name = host; portText = ""; }
                else { name = host.Substring(0, colon); portText = host.Substring(colon + 1); }
            }

            // ポートを省略した Host は 80 番。待ち受けが 80 番のときだけ受ける。
            int actualPort;
            if (portText.Length == 0) actualPort = 80;
            else if (!int.TryParse(portText, System.Globalization.NumberStyles.None,
                         System.Globalization.CultureInfo.InvariantCulture, out actualPort)) return false;
            if (actualPort != port) return false;

            return string.Equals(name, "127.0.0.1", StringComparison.Ordinal) ||
                   string.Equals(name, "localhost", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, "[::1]", StringComparison.Ordinal);
        }

        /// <summary>
        /// Origin ヘッダーがないか、ダッシュボード自身 (http://{Host}) と同じなら true。
        /// ブラウザーは、ほかのサイトから送る POST や fetch に必ず Origin を付けるので、ここで断れる。
        /// </summary>
        public static bool IsSameOrigin(string originHeader, string hostHeader)
        {
            if (originHeader == null) return true;
            string origin = originHeader.Trim();
            if (origin.Length == 0) return true;
            if (string.IsNullOrWhiteSpace(hostHeader)) return false;
            return string.Equals(origin, "http://" + hostHeader.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Sec-Fetch-Site がほかのサイトからの要求を示しているか。
        /// (Origin を付けない GET でも、新しいブラウザーはこのヘッダーを付ける)
        /// </summary>
        public static bool IsCrossSiteFetch(string secFetchSite)
        {
            if (string.IsNullOrWhiteSpace(secFetchSite)) return false;
            string v = secFetchSite.Trim();
            return string.Equals(v, "cross-site", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(v, "same-site", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Content-Type のメディア型が application/json か (charset などの引数は問わない)。</summary>
        public static bool IsJsonContentType(string contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;
            string mediaType = contentType.Split(';')[0].Trim();
            return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>長さ以外で早く抜けない比較。どちらかが空なら false。</summary>
        public static bool ConstantTimeEquals(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
                diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
