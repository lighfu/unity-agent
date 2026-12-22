using System;
using System.Security.Cryptography;
using System.Text;
using AjisaiFlow.UnityAgent.Editor;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.Editor.Providers.BrowserBridge;

// PC の中で待ち受ける 3 つのサーバー (Web ダッシュボード、InProc MCP、ブラウザー連携) が
// 要求を受けるかどうかの判定を確かめる。
internal static class Program
{
    private static int Main()
    {
        try
        {
            TestDashboardHost();
            TestDashboardOrigin();
            TestDashboardContentType();
            TestDashboardTokenCompare();
            TestOAuthRedirectUri();
            TestOAuthCodeIsSingleUse();
            TestOAuthPkce();
            TestOAuthCodeExpires();
            TestBridgeHandshakeParse();
            TestBridgeOrigin();
            Console.WriteLine("Local server security tests passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void TestDashboardHost()
    {
        Assert(WebDashboardRequestPolicy.IsLoopbackHost("127.0.0.1:6080", 6080), "127.0.0.1 with the right port");
        Assert(WebDashboardRequestPolicy.IsLoopbackHost("localhost:6080", 6080), "localhost with the right port");
        Assert(WebDashboardRequestPolicy.IsLoopbackHost("LOCALHOST:6080", 6080), "host names are case-insensitive");
        Assert(WebDashboardRequestPolicy.IsLoopbackHost("[::1]:6080", 6080), "IPv6 loopback");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost("127.0.0.1:6081", 6080), "another port");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost("evil.example:6080", 6080), "DNS rebinding host");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost("localhost.evil.example:6080", 6080), "suffix trick");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost("192.168.1.10:6080", 6080), "LAN address");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost("127.0.0.1", 6080), "missing port means 80");
        Assert(WebDashboardRequestPolicy.IsLoopbackHost("127.0.0.1", 80), "missing port is fine on 80");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost("", 6080), "missing Host");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost(null, 6080), "null Host");
        Assert(!WebDashboardRequestPolicy.IsLoopbackHost("127.0.0.1:+6080", 6080), "signed port");
    }

    private static void TestDashboardOrigin()
    {
        Assert(WebDashboardRequestPolicy.IsSameOrigin(null, "127.0.0.1:6080"), "no Origin (same-origin GET)");
        Assert(WebDashboardRequestPolicy.IsSameOrigin("http://127.0.0.1:6080", "127.0.0.1:6080"), "same origin");
        Assert(!WebDashboardRequestPolicy.IsSameOrigin("https://evil.example", "127.0.0.1:6080"), "other site");
        Assert(!WebDashboardRequestPolicy.IsSameOrigin("http://localhost:3000", "127.0.0.1:6080"), "other local port");
        Assert(!WebDashboardRequestPolicy.IsSameOrigin("null", "127.0.0.1:6080"), "opaque origin");
        Assert(WebDashboardRequestPolicy.IsCrossSiteFetch("cross-site"), "cross-site fetch");
        Assert(WebDashboardRequestPolicy.IsCrossSiteFetch("same-site"), "same-site (another port) fetch");
        Assert(!WebDashboardRequestPolicy.IsCrossSiteFetch("same-origin"), "same-origin fetch");
        Assert(!WebDashboardRequestPolicy.IsCrossSiteFetch("none"), "typed in the address bar");
        Assert(!WebDashboardRequestPolicy.IsCrossSiteFetch(null), "older browsers");
    }

    private static void TestDashboardContentType()
    {
        Assert(WebDashboardRequestPolicy.IsJsonContentType("application/json"), "plain JSON");
        Assert(WebDashboardRequestPolicy.IsJsonContentType("application/json; charset=utf-8"), "JSON with charset");
        Assert(!WebDashboardRequestPolicy.IsJsonContentType("text/plain"), "simple request content type");
        Assert(!WebDashboardRequestPolicy.IsJsonContentType("application/x-www-form-urlencoded"), "form post");
        Assert(!WebDashboardRequestPolicy.IsJsonContentType("multipart/form-data; boundary=x"), "multipart post");
        Assert(!WebDashboardRequestPolicy.IsJsonContentType(null), "missing content type");
    }

    private static void TestDashboardTokenCompare()
    {
        Assert(WebDashboardRequestPolicy.ConstantTimeEquals("abc", "abc"), "equal tokens");
        Assert(!WebDashboardRequestPolicy.ConstantTimeEquals("abc", "abd"), "different tokens");
        Assert(!WebDashboardRequestPolicy.ConstantTimeEquals("", ""), "empty tokens never match");
        Assert(!WebDashboardRequestPolicy.ConstantTimeEquals(null, null), "null tokens never match");
        Assert(!WebDashboardRequestPolicy.ConstantTimeEquals("abc", null), "a stopped server has no token");
    }

    private static void TestOAuthRedirectUri()
    {
        Assert(MCPLocalOAuth.IsAllowedRedirectUri("http://localhost:43210/callback"), "Claude Code style callback");
        Assert(MCPLocalOAuth.IsAllowedRedirectUri("http://127.0.0.1:43210/callback"), "loopback IPv4 callback");
        Assert(MCPLocalOAuth.IsAllowedRedirectUri("http://[::1]:43210/callback"), "loopback IPv6 callback");
        Assert(MCPLocalOAuth.IsAllowedRedirectUri("cursor://anysphere.cursor-retrieval/oauth/callback"), "desktop app scheme");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri("https://evil.example/callback"), "remote https");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri("http://evil.example/callback"), "remote http");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri("http://user@localhost/callback"), "user info");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri("javascript:alert(1)"), "javascript scheme");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri("data:text/html,x"), "data scheme");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri("file:///C:/x"), "file scheme");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri("/relative"), "relative");
        Assert(!MCPLocalOAuth.IsAllowedRedirectUri(""), "empty");
    }

    private static void TestOAuthCodeIsSingleUse()
    {
        var oauth = new MCPLocalOAuth();
        Assert(!oauth.TryRedeem("never-issued", null, null, out var error), "unknown code");
        Assert(error == "invalid_grant", "unknown code is invalid_grant");
        Assert(!oauth.TryRedeem("", null, null, out error) && error == "invalid_request", "missing code");

        string redirect = "http://localhost:1234/cb";
        string code = oauth.IssueCode(redirect, null, null);
        Assert(!oauth.TryRedeem(code, "http://localhost:9999/cb", null, out _), "redirect_uri mismatch");
        Assert(!oauth.TryRedeem(code, redirect, null, out _), "a rejected code is spent");

        code = oauth.IssueCode(redirect, null, null);
        Assert(oauth.TryRedeem(code, redirect, null, out error) && error == null, "matching code");
        Assert(!oauth.TryRedeem(code, redirect, null, out _), "a code cannot be used twice");
    }

    private static void TestOAuthPkce()
    {
        var oauth = new MCPLocalOAuth();
        string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        string challenge;
        using (var sha = SHA256.Create())
            challenge = MCPLocalOAuth.Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
        // RFC 7636 Appendix B
        Assert(challenge == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", "S256 challenge matches RFC 7636");

        string code = oauth.IssueCode("http://localhost/cb", challenge, "S256");
        Assert(!oauth.TryRedeem(code, null, null, out var error) && error == "invalid_request", "verifier required");

        code = oauth.IssueCode("http://localhost/cb", challenge, "S256");
        Assert(!oauth.TryRedeem(code, null, "wrong-verifier", out _), "wrong verifier");

        code = oauth.IssueCode("http://localhost/cb", challenge, "S256");
        Assert(oauth.TryRedeem(code, null, verifier, out _), "right verifier");

        code = oauth.IssueCode("http://localhost/cb", "plain-secret", "plain");
        Assert(oauth.TryRedeem(code, null, "plain-secret", out _), "plain method");

        Assert(MCPLocalOAuth.IsSupportedChallengeMethod("S256"), "S256 supported");
        Assert(MCPLocalOAuth.IsSupportedChallengeMethod(null), "no method");
        Assert(!MCPLocalOAuth.IsSupportedChallengeMethod("S512"), "unknown method");
    }

    private static void TestOAuthCodeExpires()
    {
        var now = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var oauth = new MCPLocalOAuth(() => now);
        string code = oauth.IssueCode("http://localhost/cb", null, null);
        now = now.AddSeconds(MCPLocalOAuth.CodeLifetimeSeconds + 1);
        Assert(!oauth.TryRedeem(code, null, null, out _), "expired code");
    }

    private static void TestBridgeHandshakeParse()
    {
        string raw =
            "GET /?token=abc%2D123 HTTP/1.1\r\n" +
            "Host: 127.0.0.1:6090\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Origin: chrome-extension://enifhlicgonefacopanegifncpipiaam\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";
        var req = BrowserBridgeHandshake.Parse(raw);
        Assert(req != null, "valid upgrade request");
        Assert(req.Token == "abc-123", "token from the query");
        Assert(req.Host == "127.0.0.1:6090", "host header");
        Assert(req.Origin == "chrome-extension://enifhlicgonefacopanegifncpipiaam", "origin header");
        Assert(req.WebSocketKey == "dGhlIHNhbXBsZSBub25jZQ==", "websocket key");

        var noToken = BrowserBridgeHandshake.Parse(raw.Replace("/?token=abc%2D123", "/"));
        Assert(noToken != null && noToken.Token == null, "an unpaired extension sends no token");

        Assert(BrowserBridgeHandshake.Parse(raw.Replace("Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n", "")) == null, "missing key");
        Assert(BrowserBridgeHandshake.Parse(raw.Replace("GET ", "POST ")) == null, "not GET");
        Assert(BrowserBridgeHandshake.Parse(raw.Replace("Host: 127.0.0.1:6090\r\n",
            "Origin: https://evil.example\r\nHost: 127.0.0.1:6090\r\n")) == null, "duplicate Origin header");
    }

    private static void TestBridgeOrigin()
    {
        Assert(BrowserBridgeHandshake.IsAllowedOrigin("chrome-extension://enifhlicgonefacopanegifncpipiaam", null), "store extension");
        Assert(!BrowserBridgeHandshake.IsAllowedOrigin("https://gemini.google.com", null), "a web page");
        Assert(!BrowserBridgeHandshake.IsAllowedOrigin("http://localhost:3000", null), "a local web page");
        Assert(!BrowserBridgeHandshake.IsAllowedOrigin(null, null), "no Origin");
        Assert(!BrowserBridgeHandshake.IsAllowedOrigin("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null), "another extension");
        Assert(BrowserBridgeHandshake.IsAllowedOrigin("chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            new[] { "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" }), "a configured development extension");
        Assert(!BrowserBridgeHandshake.IsAllowedOrigin("chrome-extension://enifhlicgonefacopanegifncpipiaamx", null), "longer ID");

        var ids = BrowserBridgeHandshake.ParseExtensionIdList(" aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, not-an-id ;bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        Assert(ids.Count == 2, "only well-formed, unique IDs are kept");

        Assert(BrowserBridgeHandshake.TokenEquals("tok", "tok"), "token match");
        Assert(!BrowserBridgeHandshake.TokenEquals("tok", ""), "no pairing yet");
        Assert(!BrowserBridgeHandshake.TokenEquals(null, "tok"), "no token sent");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("FAILED: " + message);
    }
}
