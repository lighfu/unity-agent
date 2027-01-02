using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AjisaiFlow.UnityAgent.Editor;
using AjisaiFlow.UnityAgent.Editor.MCP;
using AjisaiFlow.UnityAgent.Editor.Tools;
using AjisaiFlow.UnityAgent.SDK;

internal static class Program
{
    static int _checks;
    static int Main()
    {
        try
        {
            Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", JNode.Obj(("resultId", JNode.Str("unknown"))), out string seedError) == null
                && seedError.Contains("initialized"), "reader allowed before gate seed");
            ListenerThreadTools.RefreshReaderGateOnMainThread();
            Invocation(); Validation(); MutationBinding(); AsyncImagesErrors(); ErrorPageAuthenticity(); ReaderGate(); RiskLimitMessages(); ClientWaitClamp(); FastRoutes(); TargetAliases(); SearchAndSchemas(); HttpRoutes(); OAuthRoutes(); BridgeRoutes(); CallLedger();
            ApplyResumeAfterReload(); SearchWithParameters(); ReadOnlyBatch();
            Console.WriteLine("Tool result paging integration tests passed: " + _checks + " checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { ToolResultPager.ResetForTests(); ToolCallLedger.ResetForTests(); }
    }

    static void Assert(bool condition, string message) { _checks++; if (!condition) throw new Exception(message); }
    static JNode Envelope(string name, JNode args = null, int limit = 50, int offset = 0, int maxChars = 8192) => JNode.Obj(
        ("name", JNode.Str(name)), ("arguments", args ?? JNode.Obj()), ("resultLimit", JNode.Num(limit)),
        ("resultOffset", JNode.Num(offset)), ("resultMaxChars", JNode.Num(maxChars)));
    static PendingCall Invoke(string name, JNode args = null)
    {
        var call = new PendingCall(name, args ?? JNode.Obj());
        call.MarkExecutionStart(); Invoker.Invoke(call);
        Pump(() => call.Wait(0), true);
        return call;
    }
    static void Pump(Func<bool> done, bool ticks)
    {
        var clock = Stopwatch.StartNew();
        while (!done())
        {
            if (clock.ElapsedMilliseconds > 5000) throw new Exception("operation timed out");
            if (ticks) UnityEditor.EditorApplication.Tick();
            Thread.Sleep(1);
        }
    }
    static string JoinPages(string initial, Func<JNode, string> read)
    {
        var page = JNode.Parse(initial);
        var text = new StringBuilder(page["text"].AsString);
        string id = page["resultId"].AsString;
        int total = page["page"]["total"].AsInt;
        int iterations = 0;
        while (page["page"]["hasMore"].AsBool)
        {
            int next = page["page"]["nextOffset"].AsInt;
            Assert(next > page["page"]["offset"].AsInt, "continuation did not advance");
            page = JNode.Parse(read(JNode.Obj(("resultId", JNode.Str(id)), ("offset", JNode.Num(next)), ("limit", JNode.Num(17)))));
            Assert(page["resultId"].AsString == id && page["page"]["total"].AsInt == total, "snapshot changed on continuation");
            text.Append(page["text"].AsString);
            Assert(++iterations < 1000, "continuation loop");
        }
        return text.ToString();
    }
    static void Invocation()
    {
        ToolResultPager.ResetForTests(); FixtureTools.Calls = 0;
        string eventText = null;
        Action<string, string, bool> finish = (name, text, error) => eventText = text;
        AgentMCPServer.OnCallFinish += finish;
        try
        {
            var call = Invoke("ExecuteUnityTool", Envelope("GetPagingFixture", JNode.Obj(("offset", JNode.Num(7)), ("limit", JNode.Num(9))), 3));
            Assert(call.Error == null && FixtureTools.Calls == 1, "target did not execute exactly once");
            Assert(FixtureTools.NativeOffset == 7 && FixtureTools.NativeLimit == 9, "transport options replaced native offset/limit");
            var page = JNode.Parse(call.ResultText);
            Assert(page["page"]["returned"].AsInt == 3 && page["page"]["total"].AsInt == 205, "custom envelope page ignored");
            Assert(eventText == FixtureTools.LongText && ToolCallStats.LastResultChars == FixtureTools.LongText.Length, "UI event or stats lost full result");
            Assert(JoinPages(call.ResultText, args => Invoke("ReadUnityToolResultPage", args).ResultText) == FixtureTools.LongText, "reader changed completed result");
            Assert(FixtureTools.Calls == 1, "reading continuation invoked original action");
            var reader = Invoke("ExecuteUnityTool", Envelope("ReadUnityToolResultPage", JNode.Obj(("resultId", page["resultId"]), ("offset", JNode.Num(3))), 1));
            Assert(JNode.Parse(reader.ResultText)["resultId"].AsString == page["resultId"].AsString, "reader was paged twice");
            var mixedCase = Invoke("readUnityToolResultPAGE", JNode.Obj(("resultId", page["resultId"]), ("offset", JNode.Num(3))));
            Assert(JNode.Parse(mixedCase.ResultText)["resultId"].AsString == page["resultId"].AsString, "mixed-case reader was paged twice");
            var mixedArgs = JNode.Obj(("ResultId", page["resultId"]), ("Offset", JNode.Num(3)), ("Limit", JNode.Num(2)));
            Assert(JNode.Parse(Invoke("ReadUnityToolResultPage", mixedArgs).ResultText)["page"]["returned"].AsInt == 2, "reader case-insensitive binding differs from other tools");
            var fastMixed = ListenerThreadTools.Match("readUnityToolResultPAGE", mixedArgs, out string mixedError);
            Assert(mixedError == null && JNode.Parse(fastMixed())["page"]["offset"].AsInt == 3, "fast reader case binding differs from Invoker");
            var direct = Invoke("GetPagingFixture");
            Assert(JNode.Parse(direct.ResultText)["page"]["returned"].AsInt == 50, "direct tool default is unbounded");
            Assert(Invoke("GetPagingShortFixture").ResultText == "short", "short result changed");
            UnknownSafeArguments();
            var terminal = Invoke("ExecuteUnityTool", Envelope("GetPagingFixture", offset: int.MaxValue));
            Assert(!JNode.Parse(terminal.ResultText)["page"]["hasMore"].AsBool, "terminal offset overflowed");
        }
        finally { AgentMCPServer.OnCallFinish -= finish; }
    }
    static void UnknownSafeArguments()
    {
        // #35: read-only (Safe) tools reject unknown arguments before running, like mutating ones.
        int before = FixtureTools.Calls;
        var unknown = Invoke("GetPagingFixture", JNode.Obj(("unused", JNode.Str("value"))));
        Assert(unknown.ErrorCode == -32602 && unknown.Error.Contains("unknown argument 'unused'") && unknown.Error.Contains("Accepted: offset, limit")
            && unknown.ResultText == null && FixtureTools.Calls == before, "Safe tool ran with an unknown argument: " + unknown.Error);
        var typo = Invoke("GetPagingFixture", JNode.Obj(("offs", JNode.Num(1))));
        Assert(typo.ErrorCode == -32602 && typo.Error.Contains("did you mean 'offset'") && FixtureTools.Calls == before, "Safe tool typo lacks did-you-mean: " + typo.Error);
        var caseVariant = Invoke("GetPagingFixture", JNode.Obj(("Offset", JNode.Num(5))));
        Assert(caseVariant.Error == null && FixtureTools.NativeOffset == 5 && FixtureTools.Calls == before + 1, "Safe tool rejected a case variant");
        var duplicate = Invoke("GetPagingFixture", JNode.Obj(("offset", JNode.Num(1)), ("Offset", JNode.Num(2))));
        Assert(duplicate.ErrorCode == -32602 && FixtureTools.Calls == before + 1, "Safe tool accepted two spellings of one argument");
        var wrapped = Invoke("ExecuteUnityTool", Envelope("GetPagingFixture", JNode.Obj(("unused", JNode.Str("value")))));
        Assert(wrapped.ErrorCode == -32602 && wrapped.Error.Contains("unknown argument 'unused'") && FixtureTools.Calls == before + 1,
            "wrapped Safe tool ran with an unknown argument");
        var notObject = Invoke("GetPagingFixture", JNode.Num(3));
        Assert(notObject.ErrorCode == -32602 && FixtureTools.Calls == before + 1, "Safe tool ran with non-object arguments");
        var noArgs = Invoke("GetPagingShortFixture", JNode.Obj(("x", JNode.Num(1))));
        Assert(noArgs.ErrorCode == -32602 && noArgs.Error.Contains("This tool takes no arguments."), "argument-less tool message: " + noArgs.Error);
        Assert(Invoker.SuggestArgument(new[] { "titleContains", "matchIndex", "waitForRepaint" }, "windowTitle") == "titleContains", "windowTitle hint");
        Assert(Invoker.SuggestArgument(new[] { "goName", "componentType" }, "gameObjectName") == "goName", "gameObjectName hint");
        Assert(Invoker.SuggestArgument(new[] { "componentTypeName" }, "componentType") == "componentTypeName", "componentType hint");
        Assert(Invoker.SuggestArgument(new[] { "query", "limit", "offset" }, "limt") == "limit", "limt hint");
        Assert(Invoker.SuggestArgument(new[] { "offset", "limit" }, "") == null && Invoker.SuggestArgument(new[] { "offset", "limit" }, "zzz") == null, "loose hint");
        string empty = Invoker.DescribeUnknownArguments("Fixture", new[] { "" }, new[] { "offset" });
        Assert(empty == "Fixture received an unknown argument ''. Accepted: offset.", "empty key message: " + empty);
    }
    static void Validation()
    {
        foreach (string key in new[] { "resultOffset", "resultLimit", "resultMaxChars" })
        foreach (var raw in new[] { JNode.Str("2"), JNode.NullNode, JNode.Bool(true), JNode.Num(1.5), JNode.Num(double.MaxValue), JNode.Num(double.NaN), JNode.Num(double.PositiveInfinity) })
        {
            var args = Envelope("GetPagingFixture"); args.AsObject[key] = raw;
            int before = FixtureTools.Calls;
            var result = Invoke("ExecuteUnityTool", args);
            Assert(result.ErrorCode == -32602 && result.Error != null && FixtureTools.Calls == before, "invalid envelope invoked target: " + key);
            var fastArgs = Envelope("AnswerModalDialog"); fastArgs.AsObject[key] = raw;
            int beforeFast = ModalDialogTools.Calls;
            Assert(ListenerThreadTools.Match("ExecuteUnityTool", fastArgs, out string error) == null && error != null && ModalDialogTools.Calls == beforeFast,
                "invalid envelope reached fast action: " + key);
        }
        foreach (var args in new[] { Envelope("GetPagingFixture", limit: 0), Envelope("GetPagingFixture", limit: 201), Envelope("GetPagingFixture", offset: -1),
            Envelope("GetPagingFixture", maxChars: 1023), Envelope("GetPagingFixture", maxChars: 32769) })
        {
            int before = FixtureTools.Calls;
            Assert(Invoke("ExecuteUnityTool", args).ErrorCode == -32602 && FixtureTools.Calls == before, "invalid bounds invoked target");
        }
        foreach (var raw in new[] { JNode.Str("0"), JNode.Bool(false), JNode.Num(0.5), JNode.NullNode })
        {
            var args = JNode.Obj(("resultId", JNode.Str("unknown")), ("offset", raw));
            Assert(Invoke("ReadUnityToolResultPage", args).ErrorCode == -32602, "reader accepted noninteger offset");
            Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", args, out var error) == null && error != null, "fast reader accepted noninteger offset");
        }
        Assert(Invoke("ExecuteUnityTool", Envelope("ExecuteUnityTool")).Error != null, "nested Execute accepted");
        var unknownReader = JNode.Obj(("resultId", JNode.Str("unknown")), (new string('u', 30000), JNode.Str("unused")));
        var readerFailure = Invoke("ReadUnityToolResultPage", unknownReader);
        Assert(readerFailure.ErrorCode == -32602 && readerFailure.Error != null, "reader unknown-key warning bypassed result budget");
        Assert(readerFailure.Error.Length < 300, "reader echoed an unbounded unknown key");
        Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", unknownReader, out string unknownError) == null && unknownError.Length < 300,
            "fast reader unknown-key validation differs from Invoker");
        foreach (string key in new[] { "resultId", "offset", "limit", "maxChars" })
        {
            var duplicate = JNode.Obj(("resultId", JNode.Str("unknown")));
            duplicate.AsObject[key] = key == "resultId" ? JNode.Str("unknown") : JNode.Num(key == "maxChars" ? 1024 : 1);
            duplicate.AsObject[key.ToUpperInvariant()] = duplicate[key];
            Assert(Invoke("ReadUnityToolResultPage", duplicate).ErrorCode == -32602, "canonical reader argument plus case variant was accepted: " + key);
            Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", duplicate, out string duplicateError) == null && duplicateError != null,
                "fast reader accepted duplicate case variants: " + key);
        }

        // #35: the ExecuteUnityTool envelope is checked whatever the target's Risk, on every path.
        var extraEnvelope = JNode.Obj(("name", JNode.Str("GetPagingFixture")), ("arguments", JNode.Obj()), ("offset", JNode.Num(3)));
        int beforeEnvelope = FixtureTools.Calls;
        var envelopeFailure = Invoke("ExecuteUnityTool", extraEnvelope);
        Assert(envelopeFailure.ErrorCode == -32602 && envelopeFailure.Error.Contains("inside 'arguments'") && envelopeFailure.Error.Contains("unknown argument 'offset'")
            && FixtureTools.Calls == beforeEnvelope, "Safe target ran with an extra envelope key: " + envelopeFailure.Error);
        Assert(ListenerThreadTools.Match("ExecuteUnityTool", extraEnvelope, out string envelopeError) == null && envelopeError != null
            && envelopeError.Contains("inside 'arguments'"), "listener accepted an extra envelope key");
        var caseEnvelope = Invoke("ExecuteUnityTool", JNode.Obj(("Name", JNode.Str("GetPagingFixture")), ("arguments", JNode.Obj())));
        Assert(caseEnvelope.ErrorCode == -32602 && caseEnvelope.Error.Contains("did you mean 'name'") && FixtureTools.Calls == beforeEnvelope,
            "envelope case variant lacks did-you-mean: " + caseEnvelope.Error);
        var nullArguments = Invoke("ExecuteUnityTool", JNode.Obj(("name", JNode.Str("GetPagingShortFixture")), ("arguments", JNode.NullNode)));
        Assert(nullArguments.Error == null && nullArguments.ResultText == "short", "arguments:null was not treated as no arguments");

        var longKey = Invoke("GetPagingFixture", JNode.Obj((new string('u', 30000), JNode.Str("unused"))));
        Assert(longKey.ErrorCode == -32602 && !longKey.Error.Contains(new string('u', 97)) && FixtureTools.Calls == beforeEnvelope,
            "unknown-key rejection echoed an unbounded key");
        var many = JNode.Obj();
        for (int i = 0; i < 50; i++) many.AsObject["unknown" + i] = JNode.Num(i);
        var manyFailure = Invoke("GetPagingFixture", many);
        Assert(manyFailure.ErrorCode == -32602 && manyFailure.Error.Contains("and 45 more") && !manyFailure.Error.Contains("unknown49"),
            "unknown-key rejection listed every key: " + manyFailure.Error);
    }

    static void MutationBinding()
    {
        FixtureTools.Changes = 0;
        var unknown = Invoke("ExecuteUnityTool", Envelope("SetPagingFixture", JNode.Obj(("valu", JNode.Num(1)))));
        Assert(unknown.ErrorCode == -32602 && unknown.Error.Contains("valu") && unknown.Error.Contains("Accepted: value") && FixtureTools.Changes == 0,
            "unknown mutation argument fell back to the default and invoked the tool");
        var duplicate = Invoke("SetPagingFixture", JNode.Obj(("value", JNode.Num(1)), ("Value", JNode.Num(2))));
        Assert(duplicate.ErrorCode == -32602 && duplicate.Error.Contains("Pass 'value' once") && FixtureTools.Changes == 0,
            "competing spellings of one argument invoked the mutation");
        var malformed = Invoke("ExecuteUnityTool", Envelope("SetPagingFixture", JNode.Num(1)));
        Assert(malformed.ErrorCode == -32602 && FixtureTools.Changes == 0, "non-object arguments invoked the mutation with defaults");
        var misplaced = Invoke("ExecuteUnityTool", JNode.Obj(("name", JNode.Str("SetPagingFixture")), ("value", JNode.Num(4))));
        Assert(misplaced.ErrorCode == -32602 && misplaced.Error.Contains("inside 'arguments'") && FixtureTools.Changes == 0,
            "misplaced wrapper argument invoked the mutation with defaults");
        var valid = Invoke("SetPagingFixture", JNode.Obj(("Value", JNode.Num(8))));
        Assert(valid.Error == null && valid.ResultText == "8" && FixtureTools.Changes == 1, "case-insensitive mutation argument failed");
    }
    static void AsyncImagesErrors()
    {
        int before = FixtureTools.Calls;
        var async = Invoke("GetPagingAsyncFixture");
        Assert(FixtureTools.Calls == before + 1 && JNode.Parse(async.ResultText)["page"]["returned"].AsInt == 50, "async result not paged");
        var image = Invoke("GetPagingImageFixture");
        Assert(image.ImageBytes.SequenceEqual(new byte[] { 1, 2, 3 }) && image.ImageMimeType == "image/test", "page destroyed image payload");
        Assert(SceneViewTools.PendingImageBytes == null && JNode.Parse(image.ResultText)["page"]["returned"].AsInt == 50, "image slot not consumed or text unbounded");
        var choice = new PendingCall("GetPagingChoiceFixture", JNode.Obj()); Invoker.Invoke(choice);
        Assert(!choice.Wait(0), "choice completed before resolution");
        UserChoiceState.CustomText = new string('a', 20000); UserChoiceState.SelectedIndex = 0;
        Pump(() => choice.Wait(0), true);
        Assert(JNode.Parse(choice.ResultText)["page"]["hasMore"].AsBool, "resolved choice is unbounded");
        string eventError = null;
        Action<string, string, bool> finish = (name, text, isError) => { if (isError) eventError = text; };
        AgentMCPServer.OnCallFinish += finish;
        try
        {
            var failure = Invoke("GetPagingFailureFixture");
            Assert(failure.ErrorCode == -32000 && JNode.Parse(failure.Error)["page"]["hasMore"].AsBool, "exception error not bounded");
            Assert(failure.ToolFailure["tool"].AsString == "GetPagingFailureFixture", "tool failure metadata missing from exception");
            Assert(eventError.Length > 20000, "error UI event lost original text");
            Assert(JoinPages(failure.Error, args => Invoke("ReadUnityToolResultPage", args).ResultText) == eventError, "error continuation is lossy");
            var pending = new PendingCall("Fixture", JNode.Obj()); pending.SetError("message", new string('d', 30000), -32603);
            Assert(pending.Error == "message" && pending.ErrorCode == -32603 && JNode.Parse(pending.ErrorData)["page"]["hasMore"].AsBool, "error code/data not preserved");
        }
        finally { AgentMCPServer.OnCallFinish -= finish; }
    }
    static void ClientWaitClamp()
    {
        // #33: the single cap on a blocking wait, and the note that explains a cut.
        Assert(ClientWait.MaxSeconds == 50, "client wait cap is not 50 s");
        Assert(ClientWait.Clamp(90, "waitSeconds", "Call again.", out string note) == 50 && note != null
            && note.StartsWith("note: ") && note.Contains("waitSeconds=90") && note.Contains("capped at 50 s") && note.EndsWith("Call again."),
            "90 s was not capped at 50 with a note: " + note);
        Assert(ClientWait.Clamp(50, "waitSeconds", "Call again.", out note) == 50 && note == null, "50 s was cut or noted: " + note);
        Assert(ClientWait.Clamp(-5, "waitSeconds", "Call again.", out note) == 0 && note == null, "negative wait not 0 without note: " + note);
        Assert(ClientWait.Clamp(0, "waitSeconds", "Call again.", out note) == 0 && note == null, "0 s wait changed: " + note);
        Assert(ClientWait.Clamp(50, "timeoutSeconds", "Call again.", out note, 47) == 47 && note != null
            && note.Contains("timeoutSeconds=50") && note.Contains("capped at 47 s") && note.Contains("longer than 50 s"),
            "budget 47 did not cap 50 at 47 with a note: " + note);
        Assert(ClientWait.Clamp(47, "timeoutSeconds", "", out note, 47) == 47 && note == null, "request equal to budget was noted: " + note);
        Assert(ClientWait.Clamp(10, "timeoutSeconds", "Call again.", out note, -3) == 0 && note != null, "negative budget not treated as 0: " + note);
        Assert(ClientWait.Clamp(90, "waitSeconds", "", out note) == 50 && note != null && !note.EndsWith(" "), "empty hint left trailing space: " + note);
    }
    static void FastRoutes()
    {
        foreach (string name in new[] { "GetEditorState", "GetUIActionResult", "GetIMGUIInspectionResult", "AnswerModalDialog", "ListModalAutoAnswers", "GetVRChatBuildTestResult", "GetVRChatAvatarUploadResult", "GetVRChatWorldUploadResult", "GetJobResult" })
        {
            var direct = ListenerThreadTools.Match(name, JNode.Obj(), out string error);
            Assert(error == null && JNode.Parse(direct())["page"]["returned"].AsInt == 50, "fast default unbounded: " + name);
            var wrapped = ListenerThreadTools.Match("ExecuteUnityTool", Envelope(name, limit: 2), out error);
            Assert(error == null && JNode.Parse(wrapped())["page"]["returned"].AsInt == 2, "fast wrapped custom limit ignored: " + name);
        }
        // #35: listener-thread tools reject keys they do not read, direct and wrapped.
        var bogus = JNode.Obj(("bogus", JNode.Num(1)));
        foreach (string name in new[] { "GetEditorState", "GetUIActionResult", "GetIMGUIInspectionResult", "AnswerModalDialog", "ListModalAutoAnswers", "GetVRChatBuildTestResult", "GetVRChatAvatarUploadResult", "GetVRChatWorldUploadResult", "GetJobResult" })
        {
            int beforeModal = ModalDialogTools.Calls;
            Assert(ListenerThreadTools.Match(name, bogus, out string error) == null && error != null && error.Contains("unknown argument 'bogus'")
                && ModalDialogTools.Calls == beforeModal, "fast tool accepted an unknown argument: " + name);
            Assert(ListenerThreadTools.Match("ExecuteUnityTool", Envelope(name, bogus), out error) == null && error != null && error.Contains("unknown argument 'bogus'")
                && ModalDialogTools.Calls == beforeModal, "wrapped fast tool accepted an unknown argument: " + name);
        }
        // Case variants are accepted and read, like Invoker-bound tools; two spellings of one key are ambiguous.
        Assert(ListenerThreadTools.Match("GetJobResult", JNode.Obj(("JobId", JNode.Str("x")), ("WAITSECONDS", JNode.Num(3))), out string caseError) != null && caseError == null
            && ScriptJobTools.LastJob == "x" && ScriptJobTools.LastWait == 3, "fast case variant was not read: " + caseError);
        Assert(ListenerThreadTools.Match("ExecuteUnityTool", Envelope("GetJobResult", JNode.Obj(("JOBID", JNode.Str("y")))), out caseError) != null && caseError == null
            && ScriptJobTools.LastJob == "y", "wrapped fast case variant was not read: " + caseError);
        // #33: the avatar upload result is answered off the main thread with its own arguments, direct and wrapped.
        Assert(ListenerThreadTools.Match("GetVRChatAvatarUploadResult", JNode.Obj(("jobId", JNode.Str("avatarupload-1")), ("waitSeconds", JNode.Num(50))), out string uploadError) != null
            && uploadError == null && VRChatUploadTools.LastJob == "avatarupload-1" && VRChatUploadTools.LastWait == 50, "upload result route did not read its arguments: " + uploadError);
        Assert(ListenerThreadTools.Match("ExecuteUnityTool", Envelope("GetVRChatAvatarUploadResult", JNode.Obj(("waitSeconds", JNode.Str("7")))), out uploadError) != null
            && uploadError == null && VRChatUploadTools.LastJob == "" && VRChatUploadTools.LastWait == 7, "wrapped upload result route did not read its arguments: " + uploadError);
        Assert(ListenerThreadTools.Match("GetVRChatAvatarUploadResult", JNode.Obj(("jobid", JNode.Str("x")), ("waitSecs", JNode.Num(1))), out uploadError) == null
            && uploadError != null && uploadError.Contains("did you mean 'waitSeconds'"), "upload result route accepted an unknown argument: " + uploadError);
        Assert(VRChatUploadTools.LastKind == "avatar", "avatar upload result routed to the world reader");
        Assert(ListenerThreadTools.Match("GetVRChatWorldUploadResult", JNode.Obj(("jobId", JNode.Str("worldupload-1")), ("waitSeconds", JNode.Num(50))), out uploadError) != null
            && uploadError == null && VRChatUploadTools.LastKind == "world" && VRChatUploadTools.LastJob == "worldupload-1" && VRChatUploadTools.LastWait == 50,
            "world upload result route did not read its arguments: " + uploadError);
        Assert(ListenerThreadTools.Match("ExecuteUnityTool", Envelope("GetVRChatWorldUploadResult", JNode.Obj(("JobId", JNode.Str("w")))), out uploadError) != null
            && uploadError == null && VRChatUploadTools.LastKind == "world" && VRChatUploadTools.LastJob == "w" && VRChatUploadTools.LastWait == 0,
            "wrapped world upload result route did not read its arguments: " + uploadError);
        Assert(ListenerThreadTools.Match("GetJobResult", JNode.Obj(("jobId", JNode.Str("x")), ("JobId", JNode.Str("y"))), out string ambiguousError) == null
            && ambiguousError != null && ambiguousError.Contains("ambiguous"), "fast duplicate case variants accepted: " + ambiguousError);
        Assert(ListenerThreadTools.Match("ExecuteUnityTool", Envelope("GetJobResult", JNode.Obj(("jobId", JNode.Str("x")), ("JobId", JNode.Str("y")))), out ambiguousError) == null
            && ambiguousError != null && ambiguousError.Contains("ambiguous"), "wrapped fast duplicate case variants accepted: " + ambiguousError);
        Assert(ListenerThreadTools.Match("GetJobResult", JNode.Obj(("jobld", JNode.Str("x"))), out string typoError) == null && typoError.Contains("did you mean 'jobId'"),
            "fast typo lacks did-you-mean: " + typoError);
        Assert(ListenerThreadTools.Match("GetJobResult", JNode.Obj(("jobId", JNode.Str("x")), ("waitSeconds", JNode.Num(0))), out string validError) != null && validError == null,
            "fast tool rejected its own arguments");
        var badWrapped = Envelope("GetJobResult"); badWrapped.AsObject["arguments"] = JNode.Num(5);
        Assert(ListenerThreadTools.Match("ExecuteUnityTool", badWrapped, out string badWrappedError) == null && badWrappedError != null, "wrapped non-object arguments accepted");
        int modalBefore = ModalDialogTools.Calls;
        var modalCase = ListenerThreadTools.Match("AnswerModalDialog", JNode.Obj(("dryrun", JNode.Bool(true))), out string modalError);
        Assert(modalCase != null && modalError == null, "modal case variant rejected: " + modalError);
        modalCase();
        Assert(ModalDialogTools.Calls == modalBefore + 1 && ModalDialogTools.LastDryRun, "modal case variant 'dryrun' was not read as dryRun");
        Assert(ListenerThreadTools.Match("AnswerModalDialog", JNode.Obj(("DryRun", JNode.Num(1))), out modalError) == null
            && modalError != null && modalError.Contains("'dryRun' must be a boolean"), "modal case variant skipped type check: " + modalError);
        Assert(ListenerThreadTools.Match("AnswerModalDialog", JNode.Obj(("dryRun", JNode.Bool(true)), ("dryrun", JNode.Bool(false))), out modalError) == null
            && modalError != null && modalError.Contains("ambiguous") && ModalDialogTools.Calls == modalBefore + 1, "modal duplicate case variants accepted: " + modalError);
        Assert(ListenerThreadTools.Match("AnswerModalDialog", JNode.Obj(("titleContains", JNode.Str("x")), ("windowTitle", JNode.Str("y"))), out modalError) == null
            && modalError.Contains("did you mean 'titleContains'"), "modal unknown key lacks did-you-mean: " + modalError);

        string initial = ListenerThreadTools.Match("GetEditorState", JNode.Obj())();
        int before = FixtureTools.Calls;
        Assert(JoinPages(initial, args => ListenerThreadTools.Match("ReadUnityToolResultPage", args)()) == FixtureTools.LongText && FixtureTools.Calls == before,
            "fast continuation reran action or lost text");
    }
    // #36: unambiguous target-argument aliases are read as the tool's own target parameter, with an Info line.
    static string Text(PendingCall call)
    {
        Assert(call.Error == null, "alias call failed: " + call.Error);
        string text = call.ResultText;
        // Short results come back verbatim; long ones as a page object.
        return text.StartsWith("{", StringComparison.Ordinal) ? JNode.Parse(text)["text"].AsString : text;
    }
    static void TargetAliases()
    {
        const string infoGo = "Info: 'gameObjectName' was read as 'goName'.";
        foreach (bool wrapped in new[] { false, true })
        {
            Func<string, JNode, PendingCall> call = (name, args) => wrapped ? Invoke("ExecuteUnityTool", Envelope(name, args)) : Invoke(name, args);
            string text = Text(call("GetAliasTargetFixture", JNode.Obj(("gameObjectName", JNode.Str("Cube")))));
            Assert(text.StartsWith(infoGo + "\n\n", StringComparison.Ordinal) && text.EndsWith("go=Cube", StringComparison.Ordinal), "gameObjectName alias: " + text);
            text = Text(call("GetAliasTargetFixture", JNode.Obj(("name", JNode.Str("Cube")), ("depth", JNode.Num(1)))));
            Assert(text.StartsWith("Info: 'name' was read as 'goName'.", StringComparison.Ordinal) && text.Contains("go=Cube"), "name alias: " + text);
            text = Text(call("GetAliasTargetFixture", JNode.Obj(("GameObject", JNode.Str("Cube")))));
            Assert(text.StartsWith("Info: 'GameObject' was read as 'goName'.", StringComparison.Ordinal) && text.Contains("go=Cube"), "case-variant alias: " + text);
            Assert(Text(call("GetAliasTargetFixture", JNode.Obj(("goName", JNode.Str("Cube"))))) == "go=Cube", "canonical name gained an Info line");
        }

        // The target was also given: the alias stays unknown and is hinted at the target.
        var both = Invoke("GetAliasTargetFixture", JNode.Obj(("goName", JNode.Str("A")), ("name", JNode.Str("B"))));
        Assert(both.ErrorCode == -32602 && both.Error.Contains("'name' (did you mean 'goName'?)") && !both.Error.Contains("Info:"), "alias next to its target: " + both.Error);
        // Two aliases at once: neither is chosen.
        var twoAliases = Invoke("GetAliasTargetFixture", JNode.Obj(("objectName", JNode.Str("A")), ("gameObject", JNode.Str("B"))));
        Assert(twoAliases.ErrorCode == -32602 && twoAliases.Error.Contains("'objectName'") && twoAliases.Error.Contains("'gameObject'")
            && !twoAliases.Error.Contains("Info:"), "two aliases were rebound: " + twoAliases.Error);
        // A rebind followed by a bind error still says what was read as what.
        var withUnknown = Invoke("GetAliasTargetFixture", JNode.Obj(("gameObjectName", JNode.Str("A")), ("bogus", JNode.Num(1))));
        Assert(withUnknown.ErrorCode == -32602 && withUnknown.Error.StartsWith(infoGo, StringComparison.Ordinal) && withUnknown.Error.Contains("unknown argument 'bogus'"),
            "rebind before an unknown key: " + withUnknown.Error);

        // 'name' is a target only on the allow-list (SelectGameObject), never on a creation tool.
        string selected = Text(Invoke("SelectGameObject", JNode.Obj(("gameObjectName", JNode.Str("Cube")))));
        Assert(selected == "Info: 'gameObjectName' was read as 'name'.\n\nselected=Cube", "SelectGameObject alias: " + selected);
        var selectBoth = Invoke("SelectGameObject", JNode.Obj(("goName", JNode.Str("A")), ("gameObjectName", JNode.Str("B"))));
        Assert(selectBoth.ErrorCode == -32602 && selectBoth.Error.Contains("did you mean 'name'"), "SelectGameObject two aliases: " + selectBoth.Error);
        int creates = SceneTools.Creates;
        var create = Invoke("CreateGameObject", JNode.Obj(("gameObjectName", JNode.Str("X"))));
        Assert(create.ErrorCode == -32602 && !create.Error.Contains("Info:") && SceneTools.Creates == creates, "creation name was treated as a target: " + create.Error);
        Assert(Text(Invoke("CreateGameObject", JNode.Obj(("name", JNode.Str("X"))))) == "created=X" && SceneTools.Creates == creates + 1, "CreateGameObject(name) broke");

        // Two targets of one family: no rebinding.
        var twoTargets = Invoke("GetAliasTwoTargetFixture", JNode.Obj(("name", JNode.Str("X"))));
        Assert(twoTargets.ErrorCode == -32602 && !twoTargets.Error.Contains("Info:"), "two-target tool rebound: " + twoTargets.Error);

        // Two families at once on a mutating (Caution) tool.
        string avatar = Text(Invoke("SetAliasAvatarFixture", JNode.Obj(("avatarName", JNode.Str("Av")), ("goName", JNode.Str("G")))));
        Assert(avatar == "Info: 'goName' was read as 'gameObjectName'.\nInfo: 'avatarName' was read as 'avatarRootName'.\n\nav=Av;go=G", "avatar + go aliases: " + avatar);
        string window = Text(Invoke("CaptureAliasWindowFixture", JNode.Obj(("windowTitle", JNode.Str("Inspector")))));
        Assert(window == "Info: 'windowTitle' was read as 'titleContains'.\n\nwin=Inspector", "window alias: " + window);

        // DescribeUnityTool lists the aliases only for a single target.
        string described = Handlers.ImplDescribeTool("GetAliasTargetFixture");
        Assert(described.Contains("- `goName` (String) =  (also accepted: gameObjectName, name, gameObject, objectName)"), "Describe aliases: " + described);
        Assert(!Handlers.ImplDescribeTool("CreateGameObject").Contains("also accepted"), "Describe offered aliases for a creation name");
        Assert(!Handlers.ImplDescribeTool("GetAliasTwoTargetFixture").Contains("also accepted"), "Describe offered aliases for two targets");
        Assert(Handlers.ImplDescribeTool("SetAliasAvatarFixture").Contains("`avatarRootName` (String) *(required)* (also accepted: avatarName, avatarGoName)"), "Describe avatar aliases");
        Assert(Handlers.ImplDescribeTool("SelectGameObject").Contains("(also accepted: gameObjectName, goName, gameObject, objectName)"), "Describe allow-listed name aliases");

        // The table itself.
        Assert(!TargetArgumentAliases.IsTarget("MochiFitterCatalogTools", "CheckMochiFitterSupport", "avatarName"), "catalogue search treated as a target");
        Assert(TargetArgumentAliases.IsTarget("SceneTools", "SetTransform", "name") && !TargetArgumentAliases.IsTarget("SceneTools", "CreateGameObject", "name"), "name allow-list");
        Assert(TargetArgumentAliases.Rebind("HierarchyTools", "GetHierarchyTree", new[] { "name", "maxDepth", "gameObjectName" }, new[] { "goName" }, out string treeInfo).Count == 0 && treeInfo == null,
            "GetHierarchyTree has two targets and must not rebind");
        Assert(TargetArgumentAliases.Rebind("SceneTools", "SetTransform", new[] { "name", "posX" }, new[] { "gameObjectName" }, out string legacyInfo).Count == 0 && legacyInfo == null,
            "legacy alias produced an Info line");

        // AnswerModalDialog is answered on the listener thread: same table there.
        int modalBefore = ModalDialogTools.Calls;
        var direct = ListenerThreadTools.Match("AnswerModalDialog", JNode.Obj(("windowTitleContains", JNode.Str("Save"))), out string modalError);
        Assert(direct != null && modalError == null, "modal alias rejected: " + modalError);
        string page = direct();
        Assert(ModalDialogTools.Calls == modalBefore + 1 && ModalDialogTools.LastTitle == "Save", "modal alias not read as titleContains");
        Assert(JNode.Parse(page)["text"].AsString.StartsWith("Info: 'windowTitleContains' was read as 'titleContains'.\n\n", StringComparison.Ordinal), "modal alias Info line missing");
        ModalDialogTools.LastTitle = null;
        var wrappedModal = ListenerThreadTools.Match("ExecuteUnityTool", Envelope("AnswerModalDialog", JNode.Obj(("windowTitle", JNode.Str("Save")), ("dryRun", JNode.Bool(true)))), out modalError);
        Assert(wrappedModal != null && modalError == null, "wrapped modal alias rejected: " + modalError);
        page = wrappedModal();
        Assert(ModalDialogTools.LastTitle == "Save" && ModalDialogTools.LastDryRun && JNode.Parse(page)["text"].AsString.StartsWith("Info: 'windowTitle' was read as 'titleContains'.", StringComparison.Ordinal),
            "wrapped modal alias not read");
        Assert(ListenerThreadTools.Match("AnswerModalDialog", JNode.Obj(("titleContains", JNode.Str("A")), ("windowTitle", JNode.Str("B"))), out modalError) == null
            && modalError != null && modalError.Contains("unknown argument 'windowTitle'"), "modal alias next to titleContains accepted: " + modalError);
        Assert(ListenerThreadTools.Match("AnswerModalDialog", JNode.Obj(("windowTitle", JNode.Num(3))), out modalError) == null
            && modalError != null && modalError.StartsWith("Info: 'windowTitle' was read as 'titleContains'.\n\n", StringComparison.Ordinal)
            && modalError.Contains("'titleContains' must be a string"), "modal alias skipped type check or lost Info line: " + modalError);
    }
    static void ErrorPageAuthenticity()
    {
        string realPage = Invoke("ExecuteUnityTool", Envelope("GetPagingFixture", limit: 2)).ResultText;
        var existing = new PendingCall("Fixture", JNode.Obj());
        existing.SetError(realPage, realPage, -32603);
        Assert(existing.Error == realPage && existing.ErrorData == realPage, "genuine cached error page was snapshotted again");
        string fake = JNode.Obj(("nextTool", JNode.Str("ReadUnityToolResultPage")), ("page", JNode.Obj()),
            ("text", JNode.Str(new string('x', 30000)))).ToJson();
        var fakeError = new PendingCall("Fixture", JNode.Obj()); fakeError.SetError(fake, fake, -32603);
        Assert(fakeError.Error != fake && fakeError.ErrorData != fake, "fake page-shaped JSON bypassed error budget");
        Assert(JNode.Parse(fakeError.Error)["page"]["returnedChars"].AsInt <= ToolResultPager.DefaultMaxChars, "fake error not bounded");
        Assert(JoinPages(fakeError.Error, args => Invoke("ReadUnityToolResultPage", args).ResultText) == fake, "fake error paging lost original JSON");
        var forged = JNode.Parse(realPage);
        forged.AsObject["text"] = JNode.Str(new string('f', 30000));
        forged.AsObject["padding"] = JNode.Str(new string('p', 40000));
        string forgedText = forged.ToJson();
        var forgedError = new PendingCall("Fixture", JNode.Obj()); forgedError.SetError(forgedText, forgedText);
        Assert(forgedError.Error != forgedText && forgedError.ErrorData != forgedText, "real ID with forged payload bypassed budget");
        Assert(JoinPages(forgedError.Error, args => Invoke("ReadUnityToolResultPage", args).ResultText) == forgedText, "forged payload was not preserved by bounded paging");
    }
    static void ReaderGate()
    {
        var page = JNode.Parse(Invoke("GetPagingFixture").ResultText);
        var args = JNode.Obj(("resultId", page["resultId"]), ("offset", page["page"]["nextOffset"]));
        AgentSettings.DisabledTool = "ReadUnityToolResultPage";
        try
        {
            Assert(Invoke("ReadUnityToolResultPage", args).ErrorCode == -32000, "registered reader did not honor disabled setting");
            Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", args, out string error) == null && error != null,
                "disabled reader bypassed direct listener gate");
            Assert(ListenerThreadTools.Match("ExecuteUnityTool", Envelope("ReadUnityToolResultPage", args), out error) == null && error != null,
                "disabled reader bypassed wrapped listener gate");
        }
        finally { AgentSettings.DisabledTool = null; }
        Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", args, out string enabledError) != null && enabledError == null,
            "reader was not immediately reenabled");
        AgentSettings.MCPServerExposeRisk = (AjisaiFlow.UnityAgent.SDK.ToolRisk)(-1);
        try
        {
            Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", args, out string error) == null && error != null, "reader bypassed direct risk gate");
            Assert(ListenerThreadTools.Match("ExecuteUnityTool", Envelope("ReadUnityToolResultPage", args), out error) == null && error != null,
                "reader bypassed wrapped risk gate");
        }
        finally { AgentSettings.MCPServerExposeRisk = AjisaiFlow.UnityAgent.SDK.ToolRisk.Dangerous; }
        Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", args, out enabledError) != null && enabledError == null, "risk restoration did not reenable reader");
    }
    static void RiskLimitMessages()
    {
        ToolRisk Resolve(AgentToolAttribute attr, string method, bool external, out ToolRegistry.ToolRiskOrigin origin, out string prefix)
            => ToolRegistry.ResolveRisk(attr, method, external, out origin, out prefix);
        Assert(Resolve(new AgentToolAttribute("x"), "RunEditorScript", false, out var origin, out var prefix) == ToolRisk.Dangerous
            && origin == ToolRegistry.ToolRiskOrigin.NamePrefix && prefix == "Run", "Run prefix origin");
        Assert(Resolve(new AgentToolAttribute("x"), "TriggerNDMFManualBake", false, out origin, out prefix) == ToolRisk.Dangerous
            && origin == ToolRegistry.ToolRiskOrigin.NamePrefix && prefix == "Trigger", "Trigger prefix origin");
        Assert(Resolve(new AgentToolAttribute("x"), "BatchDeleteFoo", false, out origin, out prefix) == ToolRisk.Dangerous
            && origin == ToolRegistry.ToolRiskOrigin.NamePrefix && prefix == "BatchDelete", "BatchDelete prefix origin");
        Assert(Resolve(new AgentToolAttribute("x"), "GetFoo", false, out origin, out prefix) == ToolRisk.Safe
            && origin == ToolRegistry.ToolRiskOrigin.NamePrefix && prefix == "Get", "Get prefix origin");
        Assert(Resolve(new AgentToolAttribute("x"), "MakeFoo", false, out origin, out prefix) == ToolRisk.Caution
            && origin == ToolRegistry.ToolRiskOrigin.Default && prefix == null, "default origin");
        Assert(Resolve(new AgentToolAttribute("x") { Risk = ToolRisk.Dangerous }, "MakeFoo", false, out origin, out prefix) == ToolRisk.Dangerous
            && origin == ToolRegistry.ToolRiskOrigin.Explicit && prefix == null, "explicit Dangerous origin");
        Assert(Resolve(new AgentToolAttribute("x") { Risk = ToolRisk.Caution, RiskExplicit = true }, "DeleteKey", false, out origin, out prefix) == ToolRisk.Caution
            && origin == ToolRegistry.ToolRiskOrigin.Explicit && prefix == null, "RiskExplicit Caution origin");
        Assert(Resolve(new AgentToolAttribute("x"), "RunX", true, out origin, out prefix) == ToolRisk.Caution
            && origin == ToolRegistry.ToolRiskOrigin.External && prefix == null, "external origin");
        Assert(ToolRegistry.ClassifyByMethodName("RunEditorScript") == ToolRisk.Dangerous && ToolRegistry.ClassifyByMethodName("MakeFoo") == ToolRisk.Caution,
            "single-argument classifier changed");

        var info = new ToolRegistry.ToolInfo { resolvedRisk = ToolRisk.Dangerous, riskOrigin = ToolRegistry.ToolRiskOrigin.NamePrefix, riskPrefix = "Run" };
        string text = MCPRiskLimit.Rejection("RunEditorScript", info, ToolRisk.Caution);
        Assert(text.StartsWith("Tool 'RunEditorScript' has risk level Dangerous (name prefix 'Run'), which exceeds the MCP expose limit (Caution).\n", StringComparison.Ordinal),
            "rejection first line: " + text);
        foreach (var part in new[] { "'MCPServerExposeRisk'", "UnityAgent_MCPServerExposeRisk", "to Dangerous", "公開するツールのリスク上限", "Max risk of exposed tools",
            "MCP Settings", "do not change it without asking" })
            Assert(text.Contains(part), "rejection lacks " + part);
        Assert(MCPRiskLimit.Reason(new ToolRegistry.ToolInfo { riskOrigin = ToolRegistry.ToolRiskOrigin.Explicit }) == "explicit"
            && MCPRiskLimit.Reason(new ToolRegistry.ToolInfo { riskOrigin = ToolRegistry.ToolRiskOrigin.External }) == "external tool attribute"
            && MCPRiskLimit.Reason(new ToolRegistry.ToolInfo()) == "default", "risk reasons");

        var registered = ToolRegistry.GetAllTools().Single(t => t.method.Name == "GetPagingFixture");
        Assert(registered.riskOrigin == ToolRegistry.ToolRiskOrigin.Explicit && registered.riskPrefix == null, "registry did not record risk origin");

        var resultArgs = JNode.Obj(("resultId", JNode.Str("unknown")));
        AgentSettings.MCPServerExposeRisk = (ToolRisk)(-1);
        try
        {
            string describe = Handlers.ImplDescribeTool("GetPagingFixture");
            Assert(describe.StartsWith("Error: Tool 'GetPagingFixture' has risk level Safe (explicit)", StringComparison.Ordinal)
                && describe.Contains("MCPServerExposeRisk"), "Describe rejection: " + describe);
            var call = Invoke("GetPagingFixture");
            Assert(call.ErrorCode == -32000 && call.Error.Contains("Tool 'GetPagingFixture' has risk level Safe (explicit)")
                && call.Error.Contains("MCPServerExposeRisk") && call.Error.Contains("do not change it without asking"), "Execute rejection: " + call.Error);
            Assert(call.ErrorReason.StartsWith("Tool 'GetPagingFixture' has risk level Safe (explicit)", StringComparison.Ordinal)
                && !call.ErrorReason.Contains("\n"), "Execute rejection reason: " + call.ErrorReason);
            Assert(ListenerThreadTools.Match("ReadUnityToolResultPage", resultArgs, out string error) == null && error != null
                && error.StartsWith("Tool 'ReadUnityToolResultPage' has risk level Safe (explicit)", StringComparison.Ordinal)
                && error.Contains("MCPServerExposeRisk"), "listener rejection: " + error);
        }
        finally { AgentSettings.MCPServerExposeRisk = ToolRisk.Dangerous; }
    }
    static void SearchAndSchemas()
    {
        var listing = Handlers.HandleToolsList(JNode.Obj())["tools"].AsArray;
        Assert(listing.Count == 5, "unexpected top-level tool surface");
        var execute = listing.Single(x => x["name"].AsString == "ExecuteUnityTool")["inputSchema"]["properties"];
        Assert(execute["resultOffset"]["default"].AsInt == 0 && execute["resultLimit"]["default"].AsInt == 50 && execute["resultMaxChars"]["default"].AsInt == 8192, "envelope schema mismatch");
        var search = Invoke("SearchUnityTool", JNode.Obj(("query", JNode.Str("paging fixture")), ("limit", JNode.Num(2))));
        string result = search.ResultText;
        Assert(result.IndexOf("GetPagingAsyncFixture", StringComparison.Ordinal) < result.IndexOf("GetPagingChoiceFixture", StringComparison.Ordinal), "search equal-score sort unstable");
        int marker = result.LastIndexOf("Page: ", StringComparison.Ordinal);
        var page = JNode.Parse(result.Substring(marker + 6));
        Assert(page["returned"].AsInt == 2 && page["hasMore"].AsBool, "search metadata invalid");
        var terminal = Handlers.ImplSearchTool("paging fixture", 2, int.MaxValue);
        Assert(!JNode.Parse(terminal.Substring(terminal.LastIndexOf("Page: ", StringComparison.Ordinal) + 6))["hasMore"].AsBool, "search terminal overflow");
        Assert(Invoke("SearchUnityTool", JNode.Obj(("query", JNode.Str("fixture")), ("limit", JNode.Num(0)))).ErrorCode == -32602, "search invalid limit accepted");
        Assert(Handlers.ImplDescribeTool("GetPagingFixture").Contains("arguments.offset/limit") && Handlers.ImplDescribeTool("GetPagingFixture").Contains("ReadUnityToolResultPage"), "Describe omitted paging guidance");
        var noMatches = Handlers.ImplSearchTool("not-a-fixture-name-123", 2, 1);
        Assert(JNode.Parse(noMatches.Substring(noMatches.LastIndexOf("Page: ", StringComparison.Ordinal) + 6))["total"].AsInt == 0, "empty search lost zero-total page");

        // #35: meta tools accept only the keys they read (case-insensitively).
        var searchTypo = Invoke("SearchUnityTool", JNode.Obj(("query", JNode.Str("fixture")), ("limt", JNode.Num(2))));
        Assert(searchTypo.ErrorCode == -32602 && searchTypo.Error.Contains("did you mean 'limit'"), "SearchUnityTool typo: " + searchTypo.Error);
        var describeTypo = Invoke("DescribeUnityTool", JNode.Obj(("tool", JNode.Str("GetPagingFixture"))));
        Assert(describeTypo.ErrorCode == -32602 && describeTypo.Error.Contains("Accepted: name"), "DescribeUnityTool unknown key: " + describeTypo.Error);
        var wrappedSearch = Invoke("ExecuteUnityTool", Envelope("SearchUnityTool", JNode.Obj(("q", JNode.Str("x")))));
        Assert(wrappedSearch.ErrorCode == -32602 && wrappedSearch.Error.Contains("SearchUnityTool"), "wrapped SearchUnityTool unknown key: " + wrappedSearch.Error);
        var mixedSearch = Invoke("SearchUnityTool", JNode.Obj(("Query", JNode.Str("paging fixture")), ("LIMIT", JNode.Num(2))));
        Assert(mixedSearch.Error == null && mixedSearch.ResultText.Contains("GetPagingAsyncFixture")
            && JNode.Parse(mixedSearch.ResultText.Substring(mixedSearch.ResultText.LastIndexOf("Page: ", StringComparison.Ordinal) + 6))["returned"].AsInt == 2,
            "SearchUnityTool case variants were not read");
        Assert(Invoke("SearchUnityTool", JNode.Obj(("query", JNode.Str("a")), ("Query", JNode.Str("b")))).ErrorCode == -32602, "SearchUnityTool accepted two spellings");
        var mixedDescribe = Invoke("DescribeUnityTool", JNode.Obj(("Name", JNode.Str("GetPagingFixture"))));
        Assert(mixedDescribe.Error == null && mixedDescribe.ResultText.Contains("GetPagingFixture"), "DescribeUnityTool case variant was not read");
    }
    static void ApplyResumeAfterReload()
    {
        ToolCallLedger.ResetForTests();
        PendingCall Start(string id, string runId)
        {
            var call = new PendingCall("ExecuteUnityTool", Envelope("ApplyScriptChanges", JNode.Obj(("resumeId", JNode.Str(runId)))));
            call.AttachRecord(ToolCallLedger.Register(id, "ApplyScriptChanges", "bridge", 0));
            Assert(call.TryBeginExecution(), "script run didn't start");
            Invoker.Invoke(call);
            return call;
        }
        var first = Start("c1-1", "apply-11111111");
        var second = Start("c1-2", "apply-22222222");
        UnityEditor.EditorApplication.Tick();
        Assert(Invoker.CurrentCall == null, "call leaked across a yield");
        Assert(ToolCallLedger.Lookup("c1-1", 0).Text.Contains("resumeId: apply-11111111"), "missing running receipt");
        var job = new PendingCall("RunEditorScriptAsync", JNode.Obj());
        job.AttachRecord(ToolCallLedger.Register("c1-3", "RunEditorScriptAsync", "inproc", 0));
        Assert(job.TryBeginExecution(), "job did not start");
        Invoker.Invoke(job);
        Assert(Invoker.CurrentCall == null && job.ResultText == "jobId: job-33333333", "synchronous call lost its receipt or leaked");
        string snapshot = ToolCallLedger.ExportForReload();
        Pump(() => first.Wait(0) && second.Wait(0), true);
        Assert(first.ResultText == "c1-1" && second.ResultText == "c1-2", "interleaved calls got the wrong record");
        ToolCallLedger.ResetForTests();
        ToolCallLedger.ImportAfterReload(snapshot);
        string Resolve(string id) => ToolCallLedger.ResolveReceiptId("ApplyScriptChanges", id);
        Assert(Resolve("c1-1") == "apply-11111111" && Resolve("c1-2") == "apply-22222222"
            && Resolve("missing") == "missing" && Resolve("apply-11111111") == "apply-11111111", "resume id resolved to a different run");
        Assert(Resolve("c1-3") == "c1-3" && ToolCallLedger.ResolveReceiptId("RunEditorScriptAsync", "c1-3") == "job-33333333",
            "a job and an import shared a receipt");
        Assert(ToolCallLedger.Lookup("c1-3", 0).Text.Contains("GetJobResult', arguments:{jobId:'job-33333333'}"), "unrecoverable job after reload");
        var lost = ToolCallLedger.Lookup("c1-1", 0).Text;
        Assert(StateOf(lost) == "lost_on_reload" && lost.Contains("resumeId:'apply-11111111'") && !lost.Contains("partially applied"), lost);
        Assert(ToolCallLedger.Lookup("", 0).Text.Contains("resumeId: apply-22222222"), "missing resumeId in call list");
        ToolCallLedger.ResetForTests();
    }
    static void ReadOnlyBatch()
    {
        var schema = Handlers.HandleToolsList(JNode.Obj())["tools"].AsArray.Single(x =>
            x["name"].AsString == "ExecuteUnityBatch")["inputSchema"]["properties"]["calls"];
        Assert(schema["maxItems"].AsInt == 8 && schema["minItems"].AsInt == 1, "batch limits");
        var allowed = schema["items"]["properties"]["name"]["enum"].AsArray.Select(x => x.AsString).ToArray();
        Assert(allowed.Contains("InspectGameObject") && !allowed.Contains("SelectGameObject"), "batch list");
        JNode Item(string name, JNode args = null) => JNode.Obj(("name", JNode.Str(name)), ("arguments", args ?? JNode.Obj()));
        JNode Batch(params JNode[] calls) => JNode.Obj(("calls", JNode.Arr(calls)));
        var inspect = Item("InspectGameObject", JNode.Obj(("gameObjectName", JNode.Str("Camera"))));
        var console = Item("GetConsoleLogs", JNode.Obj(("logType", JNode.Str("warning"))));
        int creates = SceneTools.Creates;
        var args = Batch(console, Item("CreateGameObject", JNode.Obj(("name", JNode.Str("notCreated")))),
            Item("SelectGameObject", JNode.Obj(("name", JNode.Str("Camera")))), Item("ExecuteUnityBatch"),
            Item("ExecuteUnityTool", Envelope("CreateGameObject")), Item("GetConsoleLogs", JNode.Obj(("typo", JNode.Str("x")))),
            Item("RunEditorScriptAsync"), inspect);
        var batch = JNode.Parse(Invoke("ExecuteUnityBatch", args).ResultText);
        Assert(batch["succeeded"].AsInt == 2 && batch["failed"].AsInt == 6 && SceneTools.Creates == creates,
            "batch executed a blocked call or skipped good calls: " + batch.ToJson());
        var items = batch["results"].AsArray;
        Assert(items.Count == 8 && items[0]["text"].AsString.Contains("warning") && items[7]["text"].AsString == "Camera", "order or alias lost");
        for (int i = 1; i < 7; i++)
            Assert(items[i]["index"].AsInt == i && !items[i]["ok"].AsBool && items[i]["error"]["code"].AsInt < 0,
                "missing per-item error " + i);
        foreach (var bad in new[] { JNode.Obj(), Batch(), Batch(Enumerable.Repeat(console, 9).ToArray()),
            JNode.Obj(("calls", JNode.Str("bad"))), JNode.Obj(("calls", JNode.Arr(console)), ("ignoreErrors", JNode.Bool(true))) })
            Assert(Invoke("ExecuteUnityBatch", bad).ErrorCode == -32602, "invalid batch accepted");
        var invalid = Batch(JNode.NullNode, JNode.Num(0), Item("InspectGameObject"), Item("GetConsoleLogs", JNode.Str("bad")),
            JNode.Obj(("name", JNode.Str("GetConsoleLogs")), ("argumants", JNode.Obj())));
        Assert(JNode.Parse(Invoke("ExecuteUnityBatch", invalid).ResultText)["failed"].AsInt == 5, "malformed item succeeded");
        try
        {
            AgentSettings.DisabledTool = "GetConsoleLogs";
            var disabled = JNode.Parse(Invoke("ExecuteUnityTool", Envelope("ExecuteUnityBatch", Batch(console, inspect))).ResultText);
            Assert(disabled["failed"].AsInt == 1 && disabled["results"][0]["error"]["code"].AsInt == -32000, "disabled tool executed");
        }
        finally { AgentSettings.DisabledTool = null; }
        var runtime = Batch(Item("InspectGameObject", JNode.Obj(("gameObjectName", JNode.Str("Error: missing")))), inspect);
        Assert(JNode.Parse(Invoke("ExecuteUnityBatch", runtime).ResultText)["failed"].AsInt == 1, "text error counted as success");
        var longText = Batch(Item("InspectGameObject", JNode.Obj(("gameObjectName", JNode.Str(FixtureTools.LongText)))));
        var snapshot = JNode.Parse(Invoke("ExecuteUnityBatch", longText).ResultText)["results"][0]["snapshot"];
        Assert(snapshot["page"]["hasMore"].AsBool && JoinPages(snapshot.ToJson(), x =>
            Invoke("ReadUnityToolResultPage", x).ResultText) == FixtureTools.LongText, "batch lost long response");
    }

    static void SearchWithParameters()
    {
        var schema = Handlers.HandleToolsList(JNode.Obj())["tools"].AsArray.Single(t => t["name"].AsString == "SearchUnityTool");
        Assert(schema["inputSchema"]["properties"]["format"]["default"].AsString == "text", "search format missing");
        var args = JNode.Obj(("query", JNode.Str("GetConsoleLogs InspectGameObject")), ("format", JNode.Str("json")));
        var result = JNode.Parse(Invoke("SearchUnityTool", args).ResultText);
        Assert(result["page"]["total"].AsInt == 2 && result["tools"].Count == 2, "exact tool search did not return both schemas");
        Assert(result["tools"].AsArray.All(t => t["batchable"].AsBool), "batch support missing in search");
        var select = JNode.Parse(Handlers.ImplSearchTool("SelectGameObject", 1, json: true))["tools"][0];
        Assert(select.Has("batchable") && !select["batchable"].AsBool, "selection must not be advertised for batching");
        var console = result["tools"][0];
        Assert(console["name"].AsString == "GetConsoleLogs" && console["risk"].AsString == "Safe"
            && console["inputSchema"]["properties"]["severity"]["default"].AsString == "all"
            && console["inputSchema"]["properties"]["maxEntries"]["default"].AsInt == 50, "missing parameter defaults");
        Assert(result["tools"][1]["inputSchema"]["required"][0].AsString == "gameObjectName", "missing required parameter");
        args.AsObject["limit"] = JNode.Num(1);
        var firstPage = JNode.Parse(Invoke("SearchUnityTool", args).ResultText);
        args.AsObject["offset"] = firstPage["page"]["nextOffset"];
        var finalPage = JNode.Parse(Invoke("SearchUnityTool", args).ResultText);
        Assert(firstPage["tools"].Count == 1 && firstPage["page"]["hasMore"].AsBool && finalPage["tools"].Count == 1
            && finalPage["tools"][0]["name"].AsString == "InspectGameObject" && finalPage["page"]["nextOffset"].IsNull,
            "JSON search skipped or repeated a result");
        AgentSettings.MCPServerExposeRisk = ToolRisk.Safe;
        try
        {
            var filtered = JNode.Parse(Handlers.ImplSearchTool("RunEditorScriptAsync", 1, json: true));
            Assert(filtered["tools"].Count == 0 && filtered["page"]["total"].AsInt == 0, "restricted tool leaked to JSON search");
            Assert(!Invoke("RunEditorScripAsync").Error.Contains("RunEditorScriptAsync"), "restricted tool suggested");
        }
        finally { AgentSettings.MCPServerExposeRisk = ToolRisk.Dangerous; }
        Assert(Invoke("RunEditorScripAsync").Error.Contains("RunEditorScriptAsync"), "typo suggestion missing");
        var one = JNode.Obj(("query", JNode.Str("GetComponents")), ("format", JNode.Str("json")), ("limit", JNode.Num(1)));
        Assert(JNode.Parse(Invoke("ExecuteUnityTool", Envelope("SearchUnityTool", one)).ResultText)["tools"][0]["name"].AsString
            == "InspectGameObject", "component discovery failed");
        Assert(Invoke("ExecuteUnityTool", Envelope("GetComponents")).Error.Contains("InspectGameObject"), "unknown tool hint not visible");
        AgentSettings.DisabledTool = "InspectGameObject";
        try
        {
            Assert(JNode.Parse(Invoke("SearchUnityTool", one).ResultText)["tools"].Count == 0, "disabled tool leaked to search");
            Assert(!Invoke("GetComponents").Error.Contains("InspectGameObject"), "disabled tool suggested");
        }
        finally { AgentSettings.DisabledTool = null; }
        var logArgs = JNode.Obj(("logType", JNode.Str("error")));
        Assert(Invoke("ExecuteUnityTool", Envelope("GetConsoleLogs", logArgs)).ResultText == "error", "logType was not read as severity");
        logArgs.AsObject.Add("severity", JNode.Str("warning"));
        Assert(Invoke("GetConsoleLogs", logArgs).ErrorCode == -32602, "ambiguous log filter accepted");
        Assert(Handlers.ImplDescribeTool("getconsolelogs").Contains("also accepted: logType"), "missing console alias");
        args.AsObject["format"] = JNode.Str("yaml");
        Assert(Invoke("SearchUnityTool", args).ErrorCode == -32602, "invalid format accepted");
        args.AsObject["format"] = JNode.Str("json");
        args.AsObject["Format"] = JNode.Str("text");
        Assert(Invoke("SearchUnityTool", args).ErrorCode == -32602, "ambiguous format accepted");
    }
    static int Port()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0); socket.Start(); int port = ((IPEndPoint)socket.LocalEndpoint).Port; socket.Stop(); return port;
    }
    static JNode Post(HttpClient client, string name, JNode args, bool ticks = true)
    {
        var body = JNode.Obj(("jsonrpc", JNode.Str("2.0")), ("id", JNode.Num(1)), ("method", JNode.Str("tools/call")),
            ("params", JNode.Obj(("name", JNode.Str(name)), ("arguments", args))));
        var request = client.PostAsync("mcp", new StringContent(body.ToJson(), Encoding.UTF8, "application/json"));
        Pump(() => request.IsCompleted, ticks);
        return JNode.Parse(request.GetAwaiter().GetResult().Content.ReadAsStringAsync().GetAwaiter().GetResult());
    }
    static void HttpRoutes()
    {
        var startupPage = JNode.Parse(Invoke("GetPagingFixture").ResultText);
        var startupArgs = JNode.Obj(("resultId", startupPage["resultId"]));
        AgentSettings.DisabledTool = "ReadUnityToolResultPage";
        var server = new AgentMCPServer(); int port = Port(); server.Start(port, "test-token");
        using var client = new HttpClient { BaseAddress = new Uri("http://localhost:" + port + "/") };
        client.DefaultRequestHeaders.Add("Authorization", "Bearer test-token");
        try
        {
            Assert(Post(client, "ReadUnityToolResultPage", startupArgs, false)["error"]["code"].AsInt == -32000, "HTTP startup failed to seed disabled reader");
            AgentSettings.DisabledTool = null;
            int before = FixtureTools.Calls;
            var response = Post(client, "ExecuteUnityTool", Envelope("GetPagingFixture", limit: 4));
            string text = response["result"]["content"][0]["text"].AsString;
            Assert(JNode.Parse(text)["page"]["returned"].AsInt == 4 && FixtureTools.Calls == before + 1, "HTTP envelope not honored");
            var image = Post(client, "GetPagingImageFixture", JNode.Obj())["result"]["content"].AsArray;
            Assert(image.Count == 2 && image[1]["data"].AsString == "AQID" && image[1]["mimeType"].AsString == "image/test", "HTTP image content lost");
            MainThreadWatchdog.Stalled = true;
            var page = JNode.Parse(text);
            var reader = Post(client, "ReadUnityToolResultPage", JNode.Obj(("resultId", page["resultId"]), ("offset", page["page"]["nextOffset"])), false);
            Assert(JNode.Parse(reader["result"]["content"][0]["text"].AsString)["resultId"].AsString == page["resultId"].AsString, "HTTP reader blocked behind main thread");
            int beforeFast = ModalDialogTools.Calls;
            var invalid = Post(client, "ExecuteUnityTool", Envelope("AnswerModalDialog", limit: 0), false);
            Assert(invalid["error"]["code"].AsInt == -32602 && ModalDialogTools.Calls == beforeFast, "HTTP invalid fast envelope performed mutation");
            var malformedModal = Post(client, "ExecuteUnityTool", Envelope("AnswerModalDialog", JNode.Obj(("button", JNode.Str("OK")), ("titleContains", JNode.Str("x")), ("windowTitle", JNode.Str("y")))), false);
            Assert(malformedModal["error"]["code"].AsInt == -32602 && ModalDialogTools.Calls == beforeFast
                && malformedModal["error"]["data"]["tool"].AsString == "AnswerModalDialog"
                && malformedModal["error"]["data"]["suggestions"].Count > 0, "HTTP malformed modal request lost diagnostics or performed mutation");
            var fast = Post(client, "ExecuteUnityTool", Envelope("GetEditorState", limit: 2), false);
            Assert(JNode.Parse(fast["result"]["content"][0]["text"].AsString)["page"]["returned"].AsInt == 2, "HTTP fast result unbounded");
            var bogus = JNode.Obj(("bogus", JNode.Num(1)));
            var directBogus = Post(client, "GetEditorState", bogus, false);
            Assert(directBogus["error"]["code"].AsInt == -32602 && directBogus["error"]["data"]["tool"].AsString == "GetEditorState",
                "HTTP fast unknown argument was not rejected during stall: " + directBogus.ToJson());
            var wrappedBogus = Post(client, "ExecuteUnityTool", Envelope("GetEditorState", bogus), false);
            Assert(wrappedBogus["error"]["code"].AsInt == -32602 && wrappedBogus["error"]["data"]["tool"].AsString == "GetEditorState",
                "HTTP wrapped fast unknown argument was not rejected during stall: " + wrappedBogus.ToJson());
            AgentSettings.DisabledTool = "ReadUnityToolResultPage";
            Assert(Post(client, "ReadUnityToolResultPage", startupArgs, false)["error"]["code"].AsInt == -32000, "HTTP direct disabled reader allowed during stall");
            Assert(Post(client, "ExecuteUnityTool", Envelope("ReadUnityToolResultPage", startupArgs), false)["error"]["code"].AsInt == -32000, "HTTP wrapped disabled reader allowed during stall");
            AgentSettings.DisabledTool = null;
            Assert(Post(client, "ReadUnityToolResultPage", startupArgs, false)["result"]["content"].AsArray != null, "HTTP reenabled reader required main-thread wait");
            AgentSettings.MCPServerExposeRisk = (AjisaiFlow.UnityAgent.SDK.ToolRisk)(-1);
            Assert(Post(client, "ReadUnityToolResultPage", startupArgs, false)["error"]["code"].AsInt == -32000, "HTTP reader risk gate bypassed");
            AgentSettings.MCPServerExposeRisk = AjisaiFlow.UnityAgent.SDK.ToolRisk.Dangerous;
            EditorStateTools.Throw = true;
            var failure = Post(client, "ExecuteUnityTool", Envelope("GetEditorState", limit: 1, maxChars: 1024), false);
            var result = failure["result"];
            var errorPage = JNode.Parse(result["structuredContent"]["detail"].AsString);
            Assert(result["isError"].AsBool && result["structuredContent"]["tool"].AsString == "GetEditorState"
                && errorPage["page"]["limit"].AsInt == 1
                && errorPage["page"]["maxChars"].AsInt == 1024 && errorPage["page"]["returnedChars"].AsInt <= 1024,
                "HTTP fast exception ignored requested budget or lost tool error");
            EditorStateTools.Throw = false;
        }
        finally { EditorStateTools.Throw = false; AgentSettings.DisabledTool = null; AgentSettings.MCPServerExposeRisk = AjisaiFlow.UnityAgent.SDK.ToolRisk.Dangerous;
            MainThreadWatchdog.Stalled = false; server.Stop(); }
    }
    static void OAuthRoutes()
    {
        const string redirect = "http://127.0.0.1:45678/callback";
        const string challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"; // RFC 7636 Appendix B
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        int port = Port();
        var server = new AgentMCPServer();
        server.Start(port, "test-token");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri("http://localhost:" + port + "/") };
        Task<HttpResponseMessage> Authorize(string uri) => client.GetAsync("authorize?response_type=code&client_id=test&state=s1&code_challenge="
            + challenge + "&code_challenge_method=S256&redirect_uri=" + Uri.EscapeDataString(uri));
        (int Status, string Body) Token(params (string Key, string Value)[] form)
        {
            using var response = client.PostAsync("token", new FormUrlEncodedContent(
                form.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)))).GetAwaiter().GetResult();
            return ((int)response.StatusCode, response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
        }
        string Finish(Task<HttpResponseMessage> task)
        {
            Pump(() => task.IsCompleted, true);
            using var response = task.GetAwaiter().GetResult();
            Assert((int)response.StatusCode == 302, "authorize did not redirect");
            return response.Headers.Location.OriginalString;
        }
        try
        {
            UnityEditor.EditorUtility.DialogCount = 0;
            var bare = Token();
            Assert(bare.Status == 400 && !bare.Body.Contains("test-token"), "token issued without a grant");
            var guessed = Token(("grant_type", "authorization_code"), ("code", "guess"));
            Assert(guessed.Status == 400 && !guessed.Body.Contains("test-token"), "token issued for an unknown code");
            using (var remote = Authorize("https://example.com/cb").GetAwaiter().GetResult())
                Assert((int)remote.StatusCode == 400, "non-loopback redirect accepted");
            Assert(UnityEditor.EditorUtility.DialogCount == 0, "invalid request reached the dialog");

            UnityEditor.EditorUtility.DialogAnswer = true;
            string location = Finish(Authorize(redirect));
            Assert(UnityEditor.EditorUtility.DialogCount == 1, "authorize did not ask the user");
            Assert(location.StartsWith(redirect + "?code=") && location.EndsWith("&state=s1"), "wrong redirect");
            string code = location.Substring((redirect + "?code=").Length).Split('&')[0];
            var issued = Token(("grant_type", "authorization_code"), ("code", code), ("redirect_uri", redirect), ("code_verifier", verifier));
            Assert(issued.Status == 200 && JNode.Parse(issued.Body)["access_token"].AsString == "test-token", "approved code was not redeemed");
            Assert(Token(("grant_type", "authorization_code"), ("code", code), ("code_verifier", verifier)).Status == 400, "code redeemed twice");

            // Stop releases a request that is still waiting for the user.
            var waiting = Authorize(redirect);
            Thread.Sleep(200);
            Assert(!waiting.IsCompleted, "authorize answered without the user");
            server.Stop();
            Pump(() => waiting.IsCompleted, false);
            Assert(waiting.IsFaulted || waiting.Result.Headers.Location?.OriginalString.Contains("code=") != true, "stopped server issued a code");

            server = new AgentMCPServer();
            server.Start(port, "test-token");
            UnityEditor.EditorUtility.DialogAnswer = false;
            Assert(Finish(Authorize(redirect)).Contains("error=access_denied"), "denied request was approved");
            int dialogs = UnityEditor.EditorUtility.DialogCount;
            Assert(Finish(Authorize(redirect)).Contains("error=temporarily_unavailable"), "denied client can ask again immediately");
            Assert(UnityEditor.EditorUtility.DialogCount == dialogs, "cooldown showed another dialog");
        }
        finally { server.Stop(); }
    }

    static void BridgeRoutes()
    {
        var startupPage = JNode.Parse(Invoke("GetPagingFixture").ResultText);
        var startupArgs = JNode.Obj(("resultId", startupPage["resultId"]));
        AgentSettings.DisabledTool = "ReadUnityToolResultPage";
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peerTask = Task.Run(() =>
        {
            var socket = listener.AcceptTcpClient();
            var reader = new System.IO.StreamReader(socket.GetStream(), Encoding.UTF8);
            var writer = new System.IO.StreamWriter(socket.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            Assert(JNode.Parse(reader.ReadLine())["type"].AsString == "hello", "Bridge hello missing");
            writer.WriteLine("{\"type\":\"hello_ack\",\"ok\":true}");
            return (socket, reader, writer);
        });
        var bridge = new AgentMCPBridgeClient(); bridge.Connect(port, "test-token");
        var peer = peerTask.GetAwaiter().GetResult();
        JNode Send(string name, JNode args, bool ticks = true)
        {
            peer.writer.WriteLine(JNode.Obj(("type", JNode.Str("call")), ("id", JNode.Str("fixture")), ("tool", JNode.Str(name)), ("args", args)).ToJson());
            var result = Task.Run(() => peer.reader.ReadLine()); Pump(() => result.IsCompleted, ticks);
            return JNode.Parse(result.GetAwaiter().GetResult());
        }
        try
        {
            var deniedStartup = Send("ReadUnityToolResultPage", startupArgs, false);
            Assert(deniedStartup["type"].AsString == "error" && deniedStartup["code"].AsInt == -32000, "Bridge startup failed to seed disabled reader");
            AgentSettings.DisabledTool = null;
            int before = FixtureTools.Calls;
            var first = Send("ExecuteUnityTool", Envelope("GetPagingFixture", limit: 4));
            var page = JNode.Parse(first["text"].AsString);
            Assert(first["type"].AsString == "result" && page["page"]["returned"].AsInt == 4 && FixtureTools.Calls == before + 1, "C# Bridge envelope not honored");
            var accepted = Send("ExecuteUnityTool", Envelope("RunEditorScriptAsync"));
            Assert(accepted["followPending"].AsBool, "accepted job is not marked for Bridge follow");
            foreach (string job in new[] { "pending", "done" })
            {
                var poll = Send("ExecuteUnityTool", Envelope("GetJobResult", JNode.Obj(("jobId", JNode.Str(job))), limit: 1), false);
                Assert(poll["followPending"].AsBool == (job == "pending"), "job state lost across paging");
            }
            var batched = Send("ExecuteUnityBatch", JNode.Obj(("calls", JNode.Arr(JNode.Obj(("name", JNode.Str("GetConsoleLogs")))))));
            Assert(JNode.Parse(batched["text"].AsString)["succeeded"].AsInt == 1, "Bridge batch call failed");
            var image = Send("GetPagingImageFixture", JNode.Obj());
            Assert(image["imageBase64"].AsString == "AQID" && image["imageMimeType"].AsString == "image/test", "C# Bridge image frame changed");
            MainThreadWatchdog.Stalled = true;
            var read = Send("ExecuteUnityTool", Envelope("ReadUnityToolResultPage", JNode.Obj(("resultId", page["resultId"]), ("offset", page["page"]["nextOffset"]))), false);
            Assert(JNode.Parse(read["text"].AsString)["resultId"].AsString == page["resultId"].AsString, "Bridge reader blocked during main-thread stall");
            int beforeFast = ModalDialogTools.Calls;
            var invalid = Send("ExecuteUnityTool", Envelope("AnswerModalDialog", limit: 0), false);
            Assert(invalid["type"].AsString == "error" && invalid["code"].AsInt == -32602 && ModalDialogTools.Calls == beforeFast, "Bridge invalid fast envelope performed mutation");
            var fast = Send("ExecuteUnityTool", Envelope("GetEditorState", limit: 2), false);
            Assert(JNode.Parse(fast["text"].AsString)["page"]["returned"].AsInt == 2, "Bridge fast result unbounded");
            var bogus = JNode.Obj(("bogus", JNode.Num(1)));
            var directBogus = Send("GetEditorState", bogus, false);
            Assert(directBogus["type"].AsString == "error" && directBogus["code"].AsInt == -32602, "Bridge fast unknown argument was not rejected during stall: " + directBogus.ToJson());
            var wrappedBogus = Send("ExecuteUnityTool", Envelope("GetEditorState", bogus), false);
            Assert(wrappedBogus["type"].AsString == "error" && wrappedBogus["code"].AsInt == -32602, "Bridge wrapped fast unknown argument was not rejected during stall: " + wrappedBogus.ToJson());
            AgentSettings.DisabledTool = "ReadUnityToolResultPage";
            Assert(Send("ReadUnityToolResultPage", startupArgs, false)["code"].AsInt == -32000, "Bridge direct disabled reader allowed during stall");
            Assert(Send("ExecuteUnityTool", Envelope("ReadUnityToolResultPage", startupArgs), false)["code"].AsInt == -32000, "Bridge wrapped disabled reader allowed during stall");
            AgentSettings.DisabledTool = null;
            Assert(Send("ReadUnityToolResultPage", startupArgs, false)["type"].AsString == "result", "Bridge reenabled reader required main-thread wait");
            AgentSettings.MCPServerExposeRisk = (AjisaiFlow.UnityAgent.SDK.ToolRisk)(-1);
            Assert(Send("ExecuteUnityTool", Envelope("ReadUnityToolResultPage", startupArgs), false)["code"].AsInt == -32000, "Bridge reader risk gate bypassed");
            AgentSettings.MCPServerExposeRisk = AjisaiFlow.UnityAgent.SDK.ToolRisk.Dangerous;
            EditorStateTools.Throw = true;
            var failure = Send("ExecuteUnityTool", Envelope("GetEditorState", limit: 1, maxChars: 1024), false);
            var errorPage = JNode.Parse(failure["message"].AsString);
            Assert(failure["type"].AsString == "error" && failure["code"].AsInt == -32000 && errorPage["page"]["limit"].AsInt == 1
                && errorPage["page"]["maxChars"].AsInt == 1024 && errorPage["page"]["returnedChars"].AsInt <= 1024,
                "Bridge fast exception ignored requested budget or became success");
            Assert(failure["failure"]["tool"].AsString == "GetEditorState", "Bridge fast exception lost execution failure metadata");
            EditorStateTools.Throw = false;
        }
        finally { EditorStateTools.Throw = false; AgentSettings.DisabledTool = null; AgentSettings.MCPServerExposeRisk = AjisaiFlow.UnityAgent.SDK.ToolRisk.Dangerous;
            MainThreadWatchdog.Stalled = false; bridge.Disconnect("test-end"); peer.socket.Dispose(); }
    }
    // ─── #37 call ledger ───
    static string Field(string text, string key)
    {
        foreach (string line in text.Split('\n'))
            if (line.StartsWith(key + ": ", StringComparison.Ordinal)) return line.Substring(key.Length + 2);
        return null;
    }
    static string StateOf(string text) => Field(text, "state")?.Split(' ')[0];
    static JNode WithDetach(JNode envelope, JNode seconds) { envelope.AsObject["detachAfterSeconds"] = seconds; return envelope; }
    static void CallLedger()
    {
        try { LedgerUnit(); LedgerEnvelope(); LedgerHttp(); LedgerBridge(); }
        finally
        {
            ToolCallLedger.ResetForTests();
            AgentMCPServer.CallTimeoutMs = 120_000;
            LedgerFixtureTools.Release = false;
            MainThreadWatchdog.Stalled = false;
        }
    }
    static void LedgerUnit()
    {
        ToolCallLedger.ResetForTests();
        string id = ToolCallLedger.NewCallId();
        Assert(System.Text.RegularExpressions.Regex.IsMatch(id, @"^c\d{18,}-\d+$"), "callId shape differs from the Bridge's: " + id);
        long nanos = long.Parse(id.Substring(1, id.IndexOf('-') - 1));
        long nowNanos = (DateTime.UtcNow.Ticks - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks) * 100;
        Assert(Math.Abs(nowNanos - nanos) < 60_000_000_000L, "callId is not Unix nanoseconds");
        Assert(ToolCallLedger.NewCallId() != ToolCallLedger.NewCallId(), "callIds repeat");
        Assert(ToolCallLedger.Register("", "X", "inproc", 0) == null && ToolCallLedger.Register(null, "X", "inproc", 0) == null, "empty id registered");

        // State names: a caller that timed out vs one that detached.
        var timedOut = ToolCallLedger.Register("u-timeout", "Bake", "inproc", 2);
        Assert(ToolCallLedger.TryStart(timedOut), "start refused");
        Assert(ToolCallLedger.StopWaiting(timedOut, ToolCallLedger.StopReason.Timeout, true) == ToolCallLedger.CallState.Running, "timeout aborted a running call");
        ToolCallLedger.CompleteSuccess(timedOut, "baked", null, null, null);
        Assert(ToolCallLedger.StateName(timedOut) == "timed_out_then_succeeded", "timed-out success name: " + ToolCallLedger.StateName(timedOut));
        ToolCallLedger.CompleteError(timedOut, "late", null, -32000, null);
        Assert(ToolCallLedger.StateName(timedOut) == "timed_out_then_succeeded", "second outcome replaced the first");
        var failedLate = ToolCallLedger.Register("u-fail", "Bake", "bridge", 2);
        ToolCallLedger.TryStart(failedLate);
        ToolCallLedger.StopWaiting(failedLate, ToolCallLedger.StopReason.ClientGone, false);
        ToolCallLedger.CompleteError(failedLate, "Error: boom", "detail", -32000, null);
        string failText = ToolCallLedger.Lookup("u-fail", 0).Text;
        Assert(StateOf(failText) == "timed_out_then_failed" && failText.Contains("error: Error: boom") && failText.Contains("errorCode: -32000")
            && failText.Contains("errorData: detail") && failText.Contains("callerStoppedWaiting: client_gone"), "failed lookup: " + failText);
        var detached = ToolCallLedger.Register("u-detach", "Bake", "inproc", 2);
        ToolCallLedger.TryStart(detached);
        ToolCallLedger.StopWaiting(detached, ToolCallLedger.StopReason.Detached, false);
        ToolCallLedger.StopWaiting(detached, ToolCallLedger.StopReason.Timeout, true);
        ToolCallLedger.CompleteSuccess(detached, "ok", null, null, null);
        string detachedText = ToolCallLedger.Lookup("u-detach", 0).Text;
        Assert(StateOf(detachedText) == "succeeded" && detachedText.Contains("callerStoppedWaiting: detached")
            && detachedText.EndsWith("--- result ---\nok", StringComparison.Ordinal), "detached lookup: " + detachedText);
        var toolError = ToolCallLedger.Register("u-toolerror", "Bake", "inproc", 2);
        ToolCallLedger.TryStart(toolError);
        ToolCallLedger.CompleteSuccess(toolError, "Error: missing", MCPToolFailure.FromText("Bake", "Error: missing"), null, null);
        Assert(ToolCallLedger.StateName(toolError) == "failed", "tool failure text was not a failed state");

        // Abort only before start; completion after an abort is ignored.
        var queued = ToolCallLedger.Register("u-queued", "Delete", "inproc", 2);
        Assert(ToolCallLedger.StopWaiting(queued, ToolCallLedger.StopReason.Detached, false) == ToolCallLedger.CallState.Queued, "detach aborted a queued call");
        Assert(ToolCallLedger.StopWaiting(queued, ToolCallLedger.StopReason.Timeout, true) == ToolCallLedger.CallState.CancelledBeforeStart, "timeout did not abort a queued call");
        Assert(!ToolCallLedger.TryStart(queued), "an aborted call was allowed to start");
        ToolCallLedger.CompleteSuccess(queued, "ran anyway", null, null, null);
        string queuedText = ToolCallLedger.Lookup("u-queued", 0).Text;
        Assert(StateOf(queuedText) == "cancelled_before_start" && !queuedText.Contains("ran anyway") && queuedText.Contains("re-running it is safe"), "abort lookup: " + queuedText);
        Assert(ToolCallLedger.StopWaiting("missing-id", ToolCallLedger.StopReason.Timeout, true) == "unknown", "unknown detach id");
        Assert(ToolCallLedger.StopWaiting("u-detach", ToolCallLedger.StopReason.Timeout, true) == "succeeded", "detach of a finished call changed its name");

        // Lookup waits off the main thread until the call finishes.
        var waited = ToolCallLedger.Register("u-wait", "Bake", "inproc", 2);
        ToolCallLedger.TryStart(waited);
        Assert(StateOf(ToolCallLedger.Lookup("u-wait", 0).Text) == "running" && ToolCallLedger.Lookup("u-wait", 0).Text.Contains("Not finished"), "running lookup");
        var finisher = Task.Run(() => { Thread.Sleep(100); ToolCallLedger.CompleteSuccess(waited, "done", null, new byte[] { 9 }, null); });
        var clock = Stopwatch.StartNew();
        var answer = ToolCallLedger.Lookup(" u-wait ", 3000);
        Assert(StateOf(answer.Text) == "succeeded" && clock.ElapsedMilliseconds < 2500 && answer.ImageBytes?.Length == 1
            && answer.ImageMimeType == "image/png" && answer.Text.Contains("image: image/png, 1 bytes (attached)"), "waiting lookup: " + answer.Text);
        finisher.Wait();
        clock.Restart();
        Assert(StateOf(ToolCallLedger.Lookup("u-detach", 2000).Text) == "succeeded" && clock.ElapsedMilliseconds < 500, "final call waited");

        // Newest first, and the not-found messages.
        string list = ToolCallLedger.Lookup("", 0).Text;
        Assert(list.StartsWith("Recent MCP tool calls (newest first, ", StringComparison.Ordinal)
            && list.IndexOf("u-wait", StringComparison.Ordinal) < list.IndexOf("u-timeout", StringComparison.Ordinal)
            && list.Contains("[caller stopped waiting: timeout]") && list.Contains("elapsed "), "listing: " + list);
        string old = ToolCallLedger.Lookup("c1000-5", 0).Text;
        Assert(old.StartsWith("Error: callId 'c1000-5' was lost on domain reload", StringComparison.Ordinal), "old id: " + old);
        string unknown = ToolCallLedger.Lookup("c" + nowNanos * 2 + "-1", 0).Text;
        Assert(unknown.StartsWith("Error: unknown callId", StringComparison.Ordinal) && unknown.Contains("Recent MCP tool calls"), "unknown id: " + unknown);
        Assert(ToolCallLedger.Lookup(new string('z', 500), 0).Text.Length < 2000 + list.Length, "unknown id echoed unbounded");

        // Entry cap: the oldest finished entries go; queued and running entries stay.
        ToolCallLedger.ConfigureForTests(3, 1_000_000, null);
        var keepRunning = ToolCallLedger.Register("cap-running", "Bake", "inproc", 0);
        ToolCallLedger.TryStart(keepRunning);
        for (int i = 0; i < 5; i++) ToolCallLedger.CompleteSuccess(ToolCallLedger.Register("cap-" + i, "Get", "inproc", 0), "r" + i, null, null, null);
        string capped = ToolCallLedger.Lookup("", 0).Text;
        Assert(capped.Contains("cap-running") && capped.Contains("cap-4") && capped.Contains("cap-3") && !capped.Contains("cap-0")
            && capped.Contains("older call(s) were evicted"), "entry cap: " + capped);
        Assert(ToolCallLedger.Lookup("cap-0", 0).Text.Contains("evicted (the ledger keeps the last 3 calls)"), "evicted id message");
        var duplicate = ToolCallLedger.Register("cap-4", "Other", "bridge", 0);
        Assert(ToolCallLedger.Lookup("cap-4", 0).Text.Contains("tool: Other") && duplicate != null, "duplicate id did not replace the older entry");

        // Size cap: older payloads are dropped, the newest result stays whole even when alone over budget.
        ToolCallLedger.ConfigureForTests(10, 100, null);
        ToolCallLedger.CompleteSuccess(ToolCallLedger.Register("size-1", "Get", "inproc", 0), new string('a', 80), null, null, null);
        ToolCallLedger.CompleteSuccess(ToolCallLedger.Register("size-2", "Get", "inproc", 0), new string('b', 80), null, null, null);
        Assert(ToolCallLedger.Lookup("size-1", 0).Text.Contains("evicted to keep the ledger within its size cap")
            && ToolCallLedger.Lookup("size-2", 0).Text.EndsWith(new string('b', 80), StringComparison.Ordinal), "size cap eviction");
        ToolCallLedger.CompleteSuccess(ToolCallLedger.Register("size-3", "Get", "inproc", 0), new string('c', 500), null, new byte[] { 1, 2, 3 }, "image/test");
        var whole = ToolCallLedger.Lookup("size-3", 0);
        Assert(whole.Text.EndsWith(new string('c', 500), StringComparison.Ordinal) && whole.ImageBytes?.Length == 3
            && ToolCallLedger.Lookup("size-2", 0).Text.Contains("evicted"), "newest over-budget result was not kept whole");

        // Domain reload: metadata only; in-flight calls become lost_on_reload.
        ToolCallLedger.ResetForTests();
        ToolCallLedger.Register("r-queued", "Delete", "bridge", 0);
        var reloadRunning = ToolCallLedger.Register("r-running", "Refresh", "inproc", 0);
        ToolCallLedger.TryStart(reloadRunning);
        ToolCallLedger.CompleteSuccess(ToolCallLedger.Register("r-done", "Get", "inproc", 0), "secret result", null, null, null);
        ToolCallLedger.AbortBeforeStart(ToolCallLedger.Register("r-aborted", "Delete", "inproc", 0));
        string exported = ToolCallLedger.ExportForReload();
        Assert(!exported.Contains("secret result"), "payload exported across reload");
        ToolCallLedger.ResetForTests();
        ToolCallLedger.Register("r-new", "Get", "inproc", 0);
        ToolCallLedger.ImportAfterReload(exported);
        ToolCallLedger.ImportAfterReload("{not json");
        ToolCallLedger.ImportAfterReload("[1, {\"id\":\"x\"}, {\"id\":\"y\",\"state\":\"Bogus\"}]");
        ToolCallLedger.ImportAfterReload(null);
        string lostQueued = ToolCallLedger.Lookup("r-queued", 0).Text;
        string lostRunning = ToolCallLedger.Lookup("r-running", 0).Text;
        string kept = ToolCallLedger.Lookup("r-done", 0).Text;
        Assert(StateOf(lostQueued) == "lost_on_reload" && lostQueued.Contains("it did not run"), "queued after reload: " + lostQueued);
        Assert(StateOf(lostRunning) == "lost_on_reload" && lostRunning.Contains("may have partially applied"), "running after reload: " + lostRunning);
        Assert(StateOf(kept) == "succeeded" && kept.Contains("not kept across the domain reload") && !kept.Contains("secret result"), "finished after reload: " + kept);
        Assert(StateOf(ToolCallLedger.Lookup("r-aborted", 0).Text) == "cancelled_before_start", "aborted after reload");
        string reloadList = ToolCallLedger.Lookup("", 0).Text;
        Assert(reloadList.IndexOf("r-new", StringComparison.Ordinal) < reloadList.IndexOf("r-done", StringComparison.Ordinal)
            && !reloadList.Contains("\nx ") && !reloadList.Contains("\ny "), "reload import order or malformed entries: " + reloadList);

        // Shared texts.
        string timeout = ToolCallLedger.DescribeTimeout("Bake", "120000ms", "c1-2", "running");
        Assert(timeout == "Tool 'Bake' did not complete within 120000ms.\ncallId: c1-2\nstate: running (Unity is still executing it; the result will be kept)\n" +
            "Read the outcome with ExecuteUnityTool(name:'GetToolCallResult', arguments:{callId:'c1-2'}) before re-running 'Bake'. The call is not retried automatically.",
            "timeout text drifted from the Bridge's: " + timeout);
        string detach = ToolCallLedger.DescribeDetached("Bake", "c1-2", "running", 45, 50);
        Assert(detach.StartsWith("callId: c1-2\ntool: Bake\nstate: running (", StringComparison.Ordinal) && detach.Contains("detachedAfterSeconds: 45\n")
            && detach.Contains("waitSeconds:50}") && detach.Contains("cannot be interrupted"), "detached text: " + detach);
        ToolCallLedger.ResetForTests();
    }
    static void LedgerEnvelope()
    {
        // #37: detachAfterSeconds is an envelope key (0..110); the Invoker ignores it.
        var accepted = Invoke("ExecuteUnityTool", WithDetach(Envelope("GetPagingShortFixture"), JNode.Num(5)));
        Assert(accepted.Error == null && accepted.ResultText == "short", "detachAfterSeconds was not accepted: " + accepted.Error);
        Assert(ToolResultRequest.DetachAfterSeconds("ExecuteUnityTool", WithDetach(Envelope("X"), JNode.Num(45))) == 45
            && ToolResultRequest.DetachAfterSeconds("GetPagingFixture", JNode.Obj(("detachAfterSeconds", JNode.Num(45)))) == 0, "DetachAfterSeconds reading");
        foreach (var bad in new[] { JNode.Num(-1), JNode.Num(111), JNode.Num(1.5), JNode.Str("x"), JNode.NullNode })
        {
            var rejected = Invoke("ExecuteUnityTool", WithDetach(Envelope("GetPagingShortFixture"), bad));
            Assert(rejected.ErrorCode == -32602 && rejected.Error.Contains("detachAfterSeconds must be an integer between 0 and 110"),
                "invalid detachAfterSeconds " + bad.ToJson() + ": " + rejected.Error);
        }
        var typo = Invoke("ExecuteUnityTool", JNode.Obj(("name", JNode.Str("GetPagingShortFixture")), ("arguments", JNode.Obj()), ("detachAfter", JNode.Num(1))));
        Assert(typo.ErrorCode == -32602 && typo.Error.Contains("did you mean 'detachAfterSeconds'") && typo.Error.Contains("detachAfterSeconds"),
            "envelope typo: " + typo.Error);
        var schema = Handlers.HandleToolsList(JNode.Obj())["tools"].AsArray.Single(x => x["name"].AsString == "ExecuteUnityTool");
        var property = schema["inputSchema"]["properties"]["detachAfterSeconds"];
        Assert(property["type"].AsString == "integer" && property["minimum"].AsInt == 0 && property["maximum"].AsInt == 110 && property["default"].AsInt == 0
            && schema["description"].AsString.Contains("GetToolCallResult"), "ExecuteUnityTool schema lacks detachAfterSeconds");
        Assert(Handlers.ImplDescribeTool("GetToolCallResult").Contains("callId") && Handlers.ImplDescribeTool("GetPagingFixture").Contains("detachAfterSeconds"),
            "Describe lacks the call ledger");
    }
    static string ToolText(JNode response) => response["result"]["content"][0]["text"].AsString;
    static void LedgerHttp()
    {
        ToolCallLedger.ResetForTests();
        var server = new AgentMCPServer(); int port = Port(); server.Start(port, "test-token");
        using var client = new HttpClient { BaseAddress = new Uri("http://localhost:" + port + "/") };
        client.DefaultRequestHeaders.Add("Authorization", "Bearer test-token");
        string Read(JNode response, bool ticks = false)
        {
            string text = ToolText(response);
            return text.StartsWith("{\"resultId\"", StringComparison.Ordinal)
                ? JoinPages(text, args => ToolText(Post(client, "ReadUnityToolResultPage", args, ticks)))
                : text;
        }
        try
        {
            // A queued call that times out is aborted: it never runs, even on a later tick.
            AgentMCPServer.CallTimeoutMs = 300;
            int changes = FixtureTools.Changes;
            var queued = Post(client, "ExecuteUnityTool", Envelope("SetPagingFixture", JNode.Obj(("value", JNode.Num(4)))), false);
            var queuedData = queued["error"]["data"];
            string queuedId = queuedData["callId"].AsString;
            Assert(queued["error"]["code"].AsInt == -32001 && !string.IsNullOrEmpty(queuedId) && queuedData["callState"].AsString == "cancelled_before_start"
                && queuedData["detail"].AsString.Contains("callId: " + queuedId) && queuedData["detail"].AsString.Contains("state: cancelled_before_start (")
                && queuedData["suggestions"][0].AsString.Contains("GetToolCallResult"), "queued timeout: " + queued.ToJson());
            for (int i = 0; i < 5; i++) UnityEditor.EditorApplication.Tick();
            Assert(FixtureTools.Changes == changes, "a call that timed out while queued ran on a later tick");
            Assert(StateOf(Read(Post(client, "GetToolCallResult", JNode.Obj(("callId", JNode.Str(queuedId))), false))) == "cancelled_before_start", "queued ledger state");

            // A running call that times out keeps running; its result is kept.
            AgentMCPServer.CallTimeoutMs = 400;
            LedgerFixtureTools.Release = false;
            var running = Post(client, "GetLedgerGatedFixture", JNode.Obj());
            string runningId = running["error"]["data"]["callId"].AsString;
            Assert(running["error"]["code"].AsInt == -32001 && running["error"]["data"]["callState"].AsString == "running", "running timeout: " + running.ToJson());
            LedgerFixtureTools.Release = true;
            Pump(() => !ToolCallLedger.IsPending(runningId), true);
            string late = Read(Post(client, "GetToolCallResult", JNode.Obj(("callId", JNode.Str(runningId))), false));
            Assert(StateOf(late) == "timed_out_then_succeeded" && late.EndsWith(LedgerFixtureTools.BigText, StringComparison.Ordinal)
                && late.Contains("callerStoppedWaiting: timeout"), "late result after timeout: " + late.Substring(0, Math.Min(400, late.Length)));

            // detachAfterSeconds replies early with the callId; the call goes on and is read off the main thread.
            AgentMCPServer.CallTimeoutMs = 120_000;
            LedgerFixtureTools.Release = false;
            int runs = LedgerFixtureTools.Runs;
            var clock = Stopwatch.StartNew();
            var detachedResponse = Post(client, "ExecuteUnityTool", WithDetach(Envelope("GetLedgerGatedFixture"), JNode.Num(1)));
            string detachedText = ToolText(detachedResponse);
            string detachedId = Field(detachedText, "callId");
            Assert(!detachedResponse["result"]["isError"].AsBool && StateOf(detachedText) == "running" && detachedText.Contains("detachedAfterSeconds: 1")
                && clock.ElapsedMilliseconds >= 900 && clock.ElapsedMilliseconds < 4000 && LedgerFixtureTools.Runs == runs + 1, "detach reply: " + detachedText);
            Assert(StateOf(ToolText(Post(client, "GetToolCallResult", JNode.Obj(("callId", JNode.Str(detachedId))), false))) == "running", "detached call stopped");
            LedgerFixtureTools.Release = true;
            Pump(() => !ToolCallLedger.IsPending(detachedId), true);
            MainThreadWatchdog.Stalled = true;
            var wrapped = Post(client, "ExecuteUnityTool", Envelope("GetToolCallResult", JNode.Obj(("callId", JNode.Str(detachedId))), limit: 10), false);
            Assert(JNode.Parse(ToolText(wrapped))["page"]["returned"].AsInt == 10, "GetToolCallResult result was not paged");
            string detachedResult = Read(wrapped);
            Assert(StateOf(detachedResult) == "succeeded" && detachedResult.Contains("callerStoppedWaiting: detached")
                && detachedResult.EndsWith(LedgerFixtureTools.BigText, StringComparison.Ordinal) && LedgerFixtureTools.Runs == runs + 1,
                "detached result read during stall: " + detachedResult.Substring(0, Math.Min(400, detachedResult.Length)));
            Assert(Read(Post(client, "GetToolCallResult", JNode.Obj(("callId", JNode.Str(detachedId)), ("waitSeconds", JNode.Num(90))), false)).Contains("waitSeconds=90 was capped at 50 s"),
                "waitSeconds cap note missing");
            var bogus = Post(client, "GetToolCallResult", JNode.Obj(("jobId", JNode.Str("x"))), false);
            Assert(bogus["error"]["code"].AsInt == -32602 && bogus["error"]["message"].AsString.Contains("Accepted: callId, waitSeconds"), "unknown GetToolCallResult key: " + bogus.ToJson());
            var missing = Post(client, "GetToolCallResult", JNode.Obj(("callId", JNode.Str("nope"))), false);
            Assert(missing["result"]["isError"].AsBool && Read(missing).StartsWith("Error: unknown callId 'nope'", StringComparison.Ordinal), "unknown callId result");
            MainThreadWatchdog.Stalled = false;

            // The image of an earlier call is attached again; the listing finds it newest first.
            Post(client, "GetPagingImageFixture", JNode.Obj());
            string listing = Read(Post(client, "ExecuteUnityTool", Envelope("GetToolCallResult"), false));
            string newest = listing.Split('\n')[1].Split(' ')[0];
            Assert(listing.StartsWith("Recent MCP tool calls (newest first", StringComparison.Ordinal) && listing.Split('\n')[1].Contains("GetPagingImageFixture")
                && listing.IndexOf(detachedId, StringComparison.Ordinal) < listing.IndexOf(runningId, StringComparison.Ordinal)
                && listing.IndexOf(runningId, StringComparison.Ordinal) < listing.IndexOf(queuedId, StringComparison.Ordinal), "listing order: " + listing);
            var image = Post(client, "GetToolCallResult", JNode.Obj(("callId", JNode.Str(newest))), false)["result"]["content"].AsArray;
            Assert(image.Count == 2 && image[1]["type"].AsString == "image" && image[1]["data"].AsString == "AQID" && image[1]["mimeType"].AsString == "image/test",
                "image was not attached again");

            // Gates: disabled tool and risk limit, like the other listener-thread tools.
            AgentSettings.DisabledTool = "GetToolCallResult";
            Assert(Post(client, "GetToolCallResult", JNode.Obj(), false)["error"]["code"].AsInt == -32000, "disabled GetToolCallResult answered");
            Assert(Post(client, "ExecuteUnityTool", Envelope("GetToolCallResult"), false)["error"]["code"].AsInt == -32000, "disabled wrapped GetToolCallResult answered");
            AgentSettings.DisabledTool = null;
            AgentSettings.MCPServerExposeRisk = (ToolRisk)(-1);
            Assert(Post(client, "GetToolCallResult", JNode.Obj(), false)["error"]["code"].AsInt == -32000, "GetToolCallResult bypassed the risk gate");
            AgentSettings.MCPServerExposeRisk = ToolRisk.Dangerous;
            Assert(ToolText(Post(client, "GetToolCallResult", JNode.Obj(), false)).StartsWith("Recent MCP tool calls", StringComparison.Ordinal), "gate not restored");

            // Main-thread fallback (in-editor agent): same text, image handed to the chat slot.
            var fallback = Invoke("GetToolCallResult", JNode.Obj(("callId", JNode.Str(newest))));
            string fallbackText = fallback.ResultText.StartsWith("{\"resultId\"", StringComparison.Ordinal)
                ? JoinPages(fallback.ResultText, args => Invoke("ReadUnityToolResultPage", args).ResultText) : fallback.ResultText;
            Assert(fallback.Error == null && StateOf(fallbackText) == "succeeded" && fallbackText.EndsWith(FixtureTools.LongText, StringComparison.Ordinal)
                && fallback.ImageBytes?.Length == 3, "main-thread GetToolCallResult: " + fallback.Error);
        }
        finally
        {
            AgentSettings.DisabledTool = null; AgentSettings.MCPServerExposeRisk = ToolRisk.Dangerous;
            MainThreadWatchdog.Stalled = false; AgentMCPServer.CallTimeoutMs = 120_000; LedgerFixtureTools.Release = true;
            Pump(() => true, true); server.Stop();
        }
    }
    static void LedgerBridge()
    {
        ToolCallLedger.ResetForTests();
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var peerTask = Task.Run(() =>
        {
            var socket = listener.AcceptTcpClient();
            var reader = new System.IO.StreamReader(socket.GetStream(), Encoding.UTF8);
            var writer = new System.IO.StreamWriter(socket.GetStream(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            Assert(JNode.Parse(reader.ReadLine())["type"].AsString == "hello", "Bridge hello missing");
            writer.WriteLine("{\"type\":\"hello_ack\",\"ok\":true}");
            return (socket, reader, writer);
        });
        var bridge = new AgentMCPBridgeClient(); bridge.Connect(port, "test-token");
        var peer = peerTask.GetAwaiter().GetResult();
        void Write(JNode frame) => peer.writer.WriteLine(frame.ToJson());
        JNode Read(bool ticks)
        {
            var line = Task.Run(() => peer.reader.ReadLine()); Pump(() => line.IsCompleted, ticks);
            return JNode.Parse(line.GetAwaiter().GetResult());
        }
        JNode Call(string id, string tool, JNode args) => JNode.Obj(("type", JNode.Str("call")), ("id", JNode.Str(id)), ("tool", JNode.Str(tool)), ("args", args));
        JNode Detach(string id, string reason, bool abort) => JNode.Obj(("type", JNode.Str("detach")), ("id", JNode.Str(id)), ("reason", JNode.Str(reason)), ("abortIfQueued", JNode.Bool(abort)));
        try
        {
            // A detach for a queued call is answered on the reader thread (no tick) and the pump skips it.
            int changes = FixtureTools.Changes;
            Write(Call("ledger-queued", "ExecuteUnityTool", Envelope("SetPagingFixture", JNode.Obj(("value", JNode.Num(9))))));
            Pump(() => ToolCallLedger.IsPending("ledger-queued"), false);
            Write(Detach("ledger-queued", "timeout", true));
            var ack = Read(false);
            Assert(ack["type"].AsString == "detach_ack" && ack["id"].AsString == "ledger-queued" && ack["state"].AsString == "cancelled_before_start", "queued detach ack: " + ack.ToJson());
            Write(Detach("ledger-unknown", "timeout", true));
            Assert(Read(false)["state"].AsString == "unknown", "unknown id was not acked as unknown");
            Write(Call("ledger-after", "GetPagingShortFixture", JNode.Obj()));
            var after = Read(true);
            Assert(after["id"].AsString == "ledger-after" && after["text"].AsString == "short" && FixtureTools.Changes == changes, "aborted bridge call ran: " + after.ToJson());

            // A detached running call keeps running; its result still goes out and is kept.
            LedgerFixtureTools.Release = false;
            Write(Call("ledger-running", "GetLedgerGatedFixture", JNode.Obj()));
            Pump(() => StateOf(ToolCallLedger.Lookup("ledger-running", 0).Text) == "running", true);
            Write(Detach("ledger-running", "detached", false));
            Assert(Read(false)["state"].AsString == "running", "running detach ack");
            LedgerFixtureTools.Release = true;
            var late = Read(true);
            Assert(late["id"].AsString == "ledger-running" && late["type"].AsString == "result", "detached bridge call did not finish");
            MainThreadWatchdog.Stalled = true;
            Write(Call("ledger-read", "ExecuteUnityTool", Envelope("GetToolCallResult", JNode.Obj(("callId", JNode.Str("ledger-running"))), limit: 200, maxChars: 32768)));
            var read = Read(false);
            string text = read["text"].AsString;
            if (text.StartsWith("{\"resultId\"", StringComparison.Ordinal)) text = JNode.Parse(text)["text"].AsString;
            Assert(read["id"].AsString == "ledger-read" && StateOf(text) == "succeeded" && text.Contains("transport: bridge")
                && text.Contains("callerStoppedWaiting: detached"), "bridge GetToolCallResult during stall: " + text.Substring(0, Math.Min(400, text.Length)));
            MainThreadWatchdog.Stalled = false;

            // The image is attached to the bridge result frame again.
            Write(Call("ledger-image", "GetPagingImageFixture", JNode.Obj()));
            Assert(Read(true)["imageBase64"].AsString == "AQID", "bridge image call");
            Write(Call("ledger-image-read", "GetToolCallResult", JNode.Obj(("callId", JNode.Str("ledger-image")))));
            var imageRead = Read(false);
            Assert(imageRead["imageBase64"].AsString == "AQID" && imageRead["imageMimeType"].AsString == "image/test", "bridge GetToolCallResult lost the image");
        }
        finally
        {
            LedgerFixtureTools.Release = true; MainThreadWatchdog.Stalled = false;
            bridge.Disconnect("test-end"); peer.socket.Dispose();
        }
    }
}
