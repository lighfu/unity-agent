using System;
using AjisaiFlow.UnityAgent.Editor.Tools;
using System.Collections.Generic;
using AjisaiFlow.UnityAgent.Editor;
using AjisaiFlow.UnityAgent.Editor.MCP;

internal static class Program
{
    private static int Main()
    {
        try
        {
            TestJsonParserRejectsMalformedInput();
            TestJsonParserDepthLimit();
            TestJsonFactoriesAndSerialization();
            TestXmlCloseTagLengthAndWhitespace();
            TestXmlUnclosedArgumentRecovery();
            TestEditorWindowStateClassify();
            TestEditorWindowStateHints();
            TestPumpVerdict();
            TestPrivateAvatarUpload();
            Console.WriteLine("Core tests passed.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static void TestJsonParserRejectsMalformedInput()
    {
        var value = JNode.Parse("{\"message\":\"A\\u0041\\n\",\"number\":-1.25e2,\"ok\":true,\"none\":null}");
        Assert(value.Type == JNode.JType.Object, "valid JSON object should parse");
        Assert(value["message"].AsString == "AA\n", "escaped string should decode");
        Assert(value["number"].AsNumber == -125, "JSON number should parse");
        Assert(value["ok"].AsBool, "JSON boolean should parse");
        Assert(value["none"].IsNull, "JSON null should parse");

        string[] malformed =
        {
            "{\"x\":1} trailing",
            "[1,]",
            "{\"x\" 1}",
            "{\"x\":}",
            "\"\\u  41\"",
            "\"unterminated",
            "trueish",
            "1.",
            "01",
            "[1\u00a02]"
        };

        foreach (var json in malformed)
            Assert(JNode.Parse(json).IsNull, "malformed JSON should return NullNode: " + json);
    }

    private static void TestJsonFactoriesAndSerialization()
    {
        Assert(JNode.Arr((JNode)null).ToJson() == "[null]", "null array items should serialize as null");
        Assert(JNode.Obj(("value", (JNode)null)).ToJson() == "{\"value\":null}",
            "null object values should serialize as null");
        Assert(JNode.Num(double.NaN).ToJson() == "null", "NaN is not valid JSON");
        Assert(JNode.Num(double.PositiveInfinity).ToJson() == "null", "Infinity is not valid JSON");
    }

    private static void TestJsonParserDepthLimit()
    {
        string moderate = "0";
        for (int i = 0; i < 64; i++)
            moderate = "[" + moderate + "]";
        Assert(!JNode.Parse(moderate).IsNull, "moderately nested JSON should parse");

        string oversized = "0";
        for (int i = 0; i < 256; i++)
            oversized = "[" + oversized + "]";
        Assert(JNode.Parse(oversized).IsNull, "excessively nested JSON should be rejected");
    }

    private static void TestXmlCloseTagLengthAndWhitespace()
    {
        const string text = "prefix<tool name='first'><arg name='value'>ok</arg  ></tool \n >suffix<tool name='second'/>";
        List<XmlToolCall> calls = XmlToolCallParser.Parse(text);
        Assert(calls.Count == 2, "both XML tool calls should be found");
        Assert(calls[0].Name == "first" && calls[0].Args["value"] == "ok", "first XML call should parse");
        Assert(text.Substring(calls[0].Index, calls[0].Length) ==
            "<tool name='first'><arg name='value'>ok</arg  ></tool \n >",
            "Length should include whitespace before the closing angle bracket");
        Assert(text[calls[0].Index + calls[0].Length] == 's', "scan should resume after the complete closing tag");
        Assert(calls[1].Name == "second", "self-closing XML call should parse after the first call");
    }

    private static void TestXmlUnclosedArgumentRecovery()
    {
        const string text = "<tool name='first'><arg name='value'>unfinished</tool><tool name='second'/>";
        List<XmlToolCall> calls = XmlToolCallParser.Parse(text);
        Assert(calls.Count == 2, "an unclosed argument should not swallow a later tool call");
        Assert(calls[0].Args["value"] == "unfinished", "unclosed argument content should remain recoverable");
        Assert(calls[1].Name == "second", "later tool call should remain discoverable");
    }

    private static void TestEditorWindowStateClassify()
    {
        // Classify(supported, foregroundKnown, foregroundIsUnity, mainWindowResolved, mainWindowMinimized)
        Assert(EditorWindowState.Classify(false, true, true, true, false) == EditorWindowState.Unknown,
            "unsupported platform should be unknown even when every reading looks like foreground");
        Assert(EditorWindowState.Classify(true, true, true, true, false) == EditorWindowState.Foreground,
            "a window of this process in front should be foreground");
        Assert(EditorWindowState.Classify(true, true, true, false, false) == EditorWindowState.Foreground,
            "foreground by process id should not need the main window (floating EditorWindow / modal in front)");
        Assert(EditorWindowState.Classify(true, true, true, true, true) == EditorWindowState.Foreground,
            "a Unity window in front wins over a minimized main window");
        Assert(EditorWindowState.Classify(true, true, false, true, false) == EditorWindowState.Background,
            "another process in front with a normal main window should be background");
        Assert(EditorWindowState.Classify(true, true, false, true, true) == EditorWindowState.Minimized,
            "a minimized main window should be minimized");
        Assert(EditorWindowState.Classify(true, true, false, false, false) == EditorWindowState.Unknown,
            "an unresolved main window with another process in front should be unknown");
        Assert(EditorWindowState.Classify(true, false, false, true, false) == EditorWindowState.Unknown,
            "an unreadable foreground window (locked / secure desktop) should be unknown, never a guess");
        Assert(EditorWindowState.Classify(true, false, false, true, true) == EditorWindowState.Minimized,
            "a minimized main window should be minimized even when the foreground window is unreadable");
        Assert(EditorWindowState.Classify(true, false, false, false, false) == EditorWindowState.Unknown,
            "nothing readable should be unknown");
        // foregroundIsUnity without foregroundKnown cannot come from the OS reader; it must not be trusted.
        Assert(EditorWindowState.Classify(true, false, true, true, false) == EditorWindowState.Unknown,
            "foreground must not be reported without a readable foreground window");
        Assert(EditorWindowState.Read() == EditorWindowState.Unknown,
            "Read should be unknown outside the Windows editor build");
    }

    private static void TestEditorWindowStateHints()
    {
        Assert(EditorWindowState.IsBehind(EditorWindowState.Background), "background is behind");
        Assert(EditorWindowState.IsBehind(EditorWindowState.Minimized), "minimized is behind");
        foreach (var state in new[] { EditorWindowState.Foreground, EditorWindowState.Unknown, null, "" })
        {
            Assert(!EditorWindowState.IsBehind(state), "not behind: " + (state ?? "null"));
            Assert(EditorWindowState.StallHint(state, 5000) == null, "no stall hint for " + (state ?? "null"));
            Assert(EditorWindowState.ProgressHint(state, true) == null, "no progress hint for " + (state ?? "null"));
            Assert(EditorWindowState.ProgressHint(state, false) == null, "no stale progress hint for " + (state ?? "null"));
        }

        foreach (var state in new[] { EditorWindowState.Background, EditorWindowState.Minimized })
        {
            string stall = EditorWindowState.StallHint(state, 1500);
            string progress = EditorWindowState.ProgressHint(state, true);
            string staleProgress = EditorWindowState.ProgressHint(state, false);
            foreach (var text in new[] { stall, progress, staleProgress })
            {
                Assert(text != null, "hint expected for " + state);
                Assert(text.Contains("BringUnityToForeground"), "hint should recommend BringUnityToForeground: " + text);
                Assert(text.Contains("ask the user"), "hint should offer asking the user: " + text);
                Assert(text.Contains("may"), "hint should stay hedged: " + text);
                Assert(text.Contains("window is " + state), "hint should name the state: " + text);
                Assert(text.Contains("focus"), "hint should warn that focus is taken: " + text);
            }
            Assert(stall.Contains("1.5s"), "stall seconds should use one decimal: " + stall);
            Assert(progress.StartsWith(" "), "progress hint is appended to a reason and should start with a space");
            Assert(progress.Contains("PumpEditorUpdates"), "progress hint should offer the no-focus PumpEditorUpdates first: " + progress);
            Assert(progress.IndexOf("PumpEditorUpdates", StringComparison.Ordinal) < progress.IndexOf("BringUnityToForeground", StringComparison.Ordinal),
                "progress hint should name PumpEditorUpdates before BringUnityToForeground: " + progress);
            Assert(!stall.Contains("PumpEditorUpdates"), "with no ticks a queued PumpEditorUpdates cannot start, so the stall hint must not suggest it: " + stall);
            Assert(progress.Contains("times out"), "progress hint should also fall back when PumpEditorUpdates times out: " + progress);
            // Stale snapshot: a stalled compile/import behind a progress window (busy, compiling: True), or the
            // compilation event with no tick since. The main thread is not ticking, so PumpEditorUpdates must not
            // be offered as the thing to try.
            Assert(staleProgress.StartsWith(" "), "stale progress hint is appended to a reason and should start with a space");
            Assert(!staleProgress.Contains("try PumpEditorUpdates"),
                "with a stale main thread the progress hint must not offer PumpEditorUpdates to try: " + staleProgress);
            Assert(staleProgress.Contains("cannot start"), "stale progress hint should say a queued call cannot start: " + staleProgress);
        }

        Assert(EditorWindowState.WantsProgressHint("compiling", true, false, false), "compiling readiness wants the progress hint");
        Assert(EditorWindowState.WantsProgressHint("importing", true, false, false), "importing readiness wants the progress hint");
        Assert(EditorWindowState.WantsProgressHint("busy", true, true, false),
            "a stalled compile behind a progress window (busy, compiling: True) wants the progress hint");
        Assert(EditorWindowState.WantsProgressHint("busy", true, false, true),
            "a stalled import behind a progress window (busy, importing: True) wants the progress hint");
        Assert(!EditorWindowState.WantsProgressHint("busy", true, false, false), "a plain progress window has no progress hint");
        Assert(!EditorWindowState.WantsProgressHint("starting", false, true, true),
            "unpumped compiling/importing values are unknown and must not trigger the hint");

        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            string stall = EditorWindowState.StallHint(EditorWindowState.Background, 1500);
            Assert(stall.Contains("1.5s") && !stall.Contains("1,5s"), "stall seconds should be culture-invariant: " + stall);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    private static void TestPumpVerdict()
    {
        // No update at all.
        Assert(PumpVerdict.Classify(0, 5.0, 5, 0) == PumpVerdict.NotAdvancing, "0 updates is NOT ADVANCING");
        Assert(PumpVerdict.Classify(0, 0, 1, 0) == PumpVerdict.NotAdvancing, "0 updates in 0 s is NOT ADVANCING");
        // One late update that ended an overrun window.
        Assert(PumpVerdict.Classify(1, 8.0, 5, 8.0) == PumpVerdict.NotAdvancing,
            "1 update with a 3 s overrun is NOT ADVANCING");
        Assert(PumpVerdict.Classify(1, 7.0, 5, 7.0) == PumpVerdict.Stalling,
            "1 update with an overrun of exactly 2 s is not past the overrun line, so STALLING");
        Assert(PumpVerdict.Classify(2, 8.0, 5, 4.0) == PumpVerdict.Stalling,
            "2 updates with a 3 s overrun advanced a little, so STALLING");
        // Gap boundary.
        Assert(PumpVerdict.Classify(50, 5.0, 5, 1.0) == PumpVerdict.Stalling, "a gap of exactly 1.0 s is STALLING");
        Assert(PumpVerdict.Classify(50, 5.0, 5, 0.999) == PumpVerdict.Advancing, "a gap just under 1 s at 10/s is ADVANCING");
        // Rate boundary.
        Assert(PumpVerdict.Classify(19, 10.0, 10, 0.6) == PumpVerdict.Stalling, "1.9 updates/s is STALLING");
        Assert(PumpVerdict.Classify(20, 10.0, 10, 0.6) == PumpVerdict.Advancing, "exactly 2 updates/s is ADVANCING");
        // Steady foreground editor (~100 Hz).
        Assert(PumpVerdict.Classify(500, 5.02, 5, 0.03) == PumpVerdict.Advancing, "a steady foreground rate is ADVANCING");
        Assert(PumpVerdict.Classify(5, -1.0, 1, 0.1) == PumpVerdict.Stalling,
            "a negative elapsed time counts as 0 s (rate 0), never as advancing");

        Assert(PumpVerdict.Rate(10, 0) == 0, "rate is 0 when no time elapsed");
        Assert(Math.Abs(PumpVerdict.Rate(19, 10.0) - 1.9) < 1e-9, "rate is updates per second");

        Assert(PumpVerdict.RequestText(5, 5) == "requested 5s", "equal request: " + PumpVerdict.RequestText(5, 5));
        Assert(PumpVerdict.RequestText(120, 45) == "requested 120s, capped at 45s", "capped: " + PumpVerdict.RequestText(120, 45));
        Assert(PumpVerdict.RequestText(0, 1) == "requested 0s, raised to the 1s minimum", "raised: " + PumpVerdict.RequestText(0, 1));
    }

    private static void TestPrivateAvatarUpload()
    {
        const string id = "avtr_test";
        Assert(PrivateAvatarUpload.CheckTarget(false, "", "") != null, "disabled create");
        Assert(PrivateAvatarUpload.CheckTarget(false, id, id) != null, "disabled update");
        Assert(PrivateAvatarUpload.CheckTarget(true, "", "") == null, "create");
        Assert(PrivateAvatarUpload.CheckTarget(true, id, id) == null, "update");
        Assert(PrivateAvatarUpload.CheckTarget(true, "", id) != null, "implicit overwrite");
        Assert(PrivateAvatarUpload.CheckTarget(true, id, "") != null, "missing target");
        Assert(PrivateAvatarUpload.CheckTarget(true, id, "avtr_other") != null, "wrong target");
        Assert(PrivateAvatarUpload.CheckRemote(id, id, "private", "me", "me") == null, "owned private");
        Assert(PrivateAvatarUpload.CheckRemote(id, id, "private", "other", "me") != null, "wrong owner");
        Assert(PrivateAvatarUpload.CheckRemote(id, id, "private", null, null) != null, "unknown owner");
        Assert(PrivateAvatarUpload.CheckRemote(id, "avtr_other", "private", "me", "me") != null, "remote mismatch");
        foreach (var status in new[] { "public", "", null, "unknown" })
            Assert(PrivateAvatarUpload.CheckRemote(id, id, status, "me", "me") != null, "non-private");
        Assert(PrivateAvatarUpload.MatchesConsent("me", "me", "a", "a", "a"), "matching consent");
        Assert(!PrivateAvatarUpload.MatchesConsent("", "me", "", "a", "a"), "no consent");
        Assert(!PrivateAvatarUpload.MatchesConsent("me", "other", "a", "a", "a"), "account changed");
        Assert(!PrivateAvatarUpload.MatchesConsent("me", "me", "a", "b", "b"), "agreement changed");
        Assert(!PrivateAvatarUpload.MatchesConsent("me", "me", "a", "a", "b"), "different dialog");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
