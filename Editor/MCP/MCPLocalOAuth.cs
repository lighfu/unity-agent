using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace AjisaiFlow.UnityAgent.Editor.MCP
{
    /// <summary>
    /// InProc MCP サーバーの OAuth 2.1 (認可コード + PKCE) のうち、Unity に依存しない部分。
    ///
    /// Bearer トークンは、次の順でしか発行しない。
    ///   1. GET /authorize で、Unity の画面で利用者が「許可」を選ぶ
    ///   2. 許可したときだけ、1 回限り・数分で切れる認可コードを redirect_uri に渡す
    ///   3. POST /token は、そのコード (と PKCE の code_verifier) を持ってきた相手にだけトークンを返す
    /// </summary>
    internal sealed class MCPLocalOAuth
    {
        public const int CodeLifetimeSeconds = 300;
        const int MaxPendingCodes = 16;

        sealed class IssuedCode
        {
            public string RedirectUri;
            public string CodeChallenge;
            public string CodeChallengeMethod;
            public DateTime ExpiresUtc;
        }

        readonly object _lock = new object();
        readonly Dictionary<string, IssuedCode> _codes = new Dictionary<string, IssuedCode>(StringComparer.Ordinal);
        readonly Func<DateTime> _utcNow;

        public MCPLocalOAuth(Func<DateTime> utcNow = null)
        {
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>
        /// 認可コードを渡してよい redirect_uri か。
        /// http はループバック (localhost / 127.0.0.1 / [::1]) だけ。https は外部のサーバーにコードが渡るので断る。
        /// デスクトップアプリの独自スキーム (cursor:// など) は受けるが、javascript: / data: / file: などは断る。
        /// </summary>
        public static bool IsAllowedRedirectUri(string redirectUri)
        {
            if (string.IsNullOrWhiteSpace(redirectUri)) return false;
            if (!Uri.TryCreate(redirectUri.Trim(), UriKind.Absolute, out var uri)) return false;
            if (!string.IsNullOrEmpty(uri.Fragment)) return false;

            string scheme = uri.Scheme.ToLowerInvariant();
            if (scheme == "http")
            {
                if (!string.IsNullOrEmpty(uri.UserInfo)) return false;
                string host = uri.Host.Trim('[', ']');
                if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
                return System.Net.IPAddress.TryParse(host, out var address) &&
                       System.Net.IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
            }

            switch (scheme)
            {
                case "https":
                case "javascript":
                case "data":
                case "file":
                case "vbscript":
                case "blob":
                case "ftp":
                case "ws":
                case "wss":
                    return false;
            }
            return true;
        }

        /// <summary>利用者が許可したあとに呼ぶ。1 回限りの認可コードを返す。</summary>
        public string IssueCode(string redirectUri, string codeChallenge, string codeChallengeMethod)
        {
            string method = string.IsNullOrEmpty(codeChallenge)
                ? null
                : (string.IsNullOrEmpty(codeChallengeMethod) ? "plain" : codeChallengeMethod);
            string code = RandomToken();
            lock (_lock)
            {
                PurgeExpired();
                // 使われないコードがたまり続けないようにする。古いものから捨てる。
                while (_codes.Count >= MaxPendingCodes)
                {
                    string oldest = null;
                    DateTime oldestExpiry = DateTime.MaxValue;
                    foreach (var kv in _codes)
                    {
                        if (kv.Value.ExpiresUtc < oldestExpiry) { oldest = kv.Key; oldestExpiry = kv.Value.ExpiresUtc; }
                    }
                    if (oldest == null) break;
                    _codes.Remove(oldest);
                }
                _codes[code] = new IssuedCode
                {
                    RedirectUri = redirectUri,
                    CodeChallenge = codeChallenge,
                    CodeChallengeMethod = method,
                    ExpiresUtc = _utcNow().AddSeconds(CodeLifetimeSeconds),
                };
            }
            return code;
        }

        /// <summary>
        /// /token に届いたコードを確かめ、使えるなら消費する (同じコードは 2 度使えない)。
        /// 失敗したときは OAuth のエラーコード (invalid_grant など) を error に入れて false を返す。
        /// </summary>
        public bool TryRedeem(string code, string redirectUri, string codeVerifier, out string error)
        {
            error = "invalid_grant";
            if (string.IsNullOrEmpty(code)) { error = "invalid_request"; return false; }

            IssuedCode issued;
            lock (_lock)
            {
                if (!_codes.TryGetValue(code, out issued)) return false;
                _codes.Remove(code);
            }

            if (issued.ExpiresUtc < _utcNow()) return false;
            if (!string.IsNullOrEmpty(redirectUri) &&
                !string.Equals(redirectUri, issued.RedirectUri, StringComparison.Ordinal)) return false;

            if (issued.CodeChallenge != null)
            {
                if (string.IsNullOrEmpty(codeVerifier)) { error = "invalid_request"; return false; }
                if (!VerifyPkce(codeVerifier, issued.CodeChallenge, issued.CodeChallengeMethod)) return false;
            }

            error = null;
            return true;
        }

        public static bool IsSupportedChallengeMethod(string method)
        {
            return string.IsNullOrEmpty(method) ||
                   string.Equals(method, "S256", StringComparison.Ordinal) ||
                   string.Equals(method, "plain", StringComparison.Ordinal);
        }

        public static bool VerifyPkce(string verifier, string challenge, string method)
        {
            if (verifier == null || challenge == null) return false;
            string expected;
            if (string.Equals(method, "S256", StringComparison.Ordinal))
            {
                using (var sha = SHA256.Create())
                    expected = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            }
            else
            {
                expected = verifier;
            }
            return FixedTimeEquals(expected, challenge);
        }

        void PurgeExpired()
        {
            var now = _utcNow();
            List<string> expired = null;
            foreach (var kv in _codes)
            {
                if (kv.Value.ExpiresUtc < now) (expired ??= new List<string>()).Add(kv.Key);
            }
            if (expired == null) return;
            foreach (var key in expired) _codes.Remove(key);
        }

        static string RandomToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return Base64Url(bytes);
        }

        internal static string Base64Url(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
