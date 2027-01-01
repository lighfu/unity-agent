package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"log"
	"net"
	"net/http/httptest"
	"os"
	"strings"
	"sync"
	"testing"
	"time"
)

// Tests for the call ledger protocol (#37): timeouts and detaches carry the callId Unity uses
// for GetToolCallResult, and "the caller stopped waiting" is kept apart from "abort".

type ledgerReply struct {
	Result *struct {
		Content []struct {
			Type, Text string
		}
		IsError           bool
		StructuredContent toolFailure
	}
	Error *struct {
		Code    int
		Message string
		Data    toolFailure
	}
}

// startLedgerCall runs a tools/call for ExecuteUnityTool with the given envelope and returns a
// channel that receives the parsed reply when the handler returns.
func startLedgerCall(t *testing.T, bridge *Bridge, ctx context.Context, envelope string) <-chan ledgerReply {
	t.Helper()
	req := rpcRequest{
		ID:     []byte("1"),
		Method: "tools/call",
		Params: json.RawMessage(`{"name":"ExecuteUnityTool","arguments":` + envelope + `}`),
	}
	out := make(chan ledgerReply, 1)
	go func() {
		rec := httptest.NewRecorder()
		bridge.handleToolsCallContext(rec, req, ctx, "")
		var reply ledgerReply
		// A canceled request context writes no reply at all.
		if rec.Body.Len() == 0 {
			out <- reply
			return
		}
		if err := json.Unmarshal(rec.Body.Bytes(), &reply); err != nil {
			t.Errorf("parse reply %q: %v", rec.Body.String(), err)
		}
		out <- reply
	}()
	return out
}

func awaitLedgerReply(t *testing.T, replies <-chan ledgerReply) ledgerReply {
	t.Helper()
	select {
	case reply := <-replies:
		return reply
	case <-time.After(5 * time.Second):
		t.Fatal("tools/call did not answer")
		return ledgerReply{}
	}
}

// readUnityFrame reads the next frame the bridge wrote to the fake Unity.
func readUnityFrame(t *testing.T, unity net.Conn, reader *bufio.Reader) wireMsg {
	t.Helper()
	_ = unity.SetReadDeadline(time.Now().Add(3 * time.Second))
	line, err := reader.ReadString('\n')
	if err != nil {
		t.Fatalf("read frame: %v", err)
	}
	var msg wireMsg
	if err := json.Unmarshal([]byte(line), &msg); err != nil {
		t.Fatalf("parse frame %q: %v", line, err)
	}
	return msg
}

func writeUnityFrame(t *testing.T, unity net.Conn, msg wireMsg) {
	t.Helper()
	data, _ := json.Marshal(msg)
	if _, err := unity.Write(append(data, '\n')); err != nil {
		t.Fatalf("write frame: %v", err)
	}
}

func TestApplyReloadGivesExactRecoveryInMessageAndData(t *testing.T) {
	bridge := newBridge("secret")
	unity, reader := startFakeUnity(t, bridge)
	replies := startLedgerCall(t, bridge, context.Background(),
		`{"name":"ApplyScriptChanges","arguments":{"assemblyNames":"private-input"}}`)
	call := readUnityFrame(t, unity, reader)
	writeUnityFrame(t, unity, wireMsg{Type: "shutdown", Reason: "domain_reload"})
	_ = unity.Close()
	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Code != errCodeInterrupted || reply.Error.Data.CallID != call.ID {
		t.Fatalf("wrong reload response: %+v", reply.Error)
	}
	for _, hint := range []string{reply.Error.Message, strings.Join(reply.Error.Data.Suggestions, " ")} {
		if !strings.Contains(hint, "ApplyScriptChanges") || !strings.Contains(hint, "resumeId:'"+call.ID+"'") ||
			!strings.Contains(hint, "GetUnityConnectionStatus") || strings.Contains(hint, "private-input") {
			t.Fatalf("wrong recovery hint: %s", hint)
		}
	}
	if !strings.Contains(reply.Error.Data.Detail, "GetToolCallResult") || strings.Contains(reply.Error.Data.Detail, "CompareAssemblyBaseline") {
		t.Fatalf("wrong fallback: %s", reply.Error.Data.Detail)
	}
	assertNotPending(t, bridge, call.ID)
}

func TestInterruptedScriptJobOnTransportClose(t *testing.T) {
	bridge := newBridge("secret")
	unity, reader := startFakeUnity(t, bridge)
	replies := startLedgerCall(t, bridge, context.Background(),
		`{"name":"RunEditorScriptAsync","arguments":{"code":"private-input"}}`)
	call := readUnityFrame(t, unity, reader)
	_ = unity.Close()
	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Code != errCodeInterrupted || !strings.Contains(reply.Error.Message, "connection lost") ||
		!strings.Contains(reply.Error.Message, "GetJobResult', arguments:{jobId:'"+call.ID+"'") ||
		strings.Contains(reply.Error.Message, "private-input") {
		t.Fatalf("wrong script recovery response: %+v", reply.Error)
	}
	assertNotPending(t, bridge, call.ID)
}

func TestEditorQuitDoesNotSuggestResumingSessionState(t *testing.T) {
	bridge := newBridge("secret")
	unity, reader := startFakeUnity(t, bridge)
	replies := startLedgerCall(t, bridge, context.Background(),
		`{"name":"ApplyScriptChanges","arguments":{}}`)
	call := readUnityFrame(t, unity, reader)
	writeUnityFrame(t, unity, wireMsg{Type: "shutdown", Reason: "editor_quit"})
	_ = unity.Close()
	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Code != errCodeInterrupted || reply.Error.Data.CallID != "" ||
		!strings.Contains(reply.Error.Message, "editor quit") {
		t.Fatalf("wrong quit response: %+v", reply.Error)
	}
	for _, text := range []string{reply.Error.Message, reply.Error.Data.Detail, strings.Join(reply.Error.Data.Suggestions, " ")} {
		if strings.Contains(text, "resumeId") || strings.Contains(text, "GetToolCallResult") || strings.Contains(text, call.ID) {
			t.Fatalf("cannot resume after an Editor quit: %s", text)
		}
	}
	assertNotPending(t, bridge, call.ID)
}

type syncBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *syncBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *syncBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.String()
}

func captureLog(t *testing.T) *syncBuffer {
	buffer := &syncBuffer{}
	log.SetOutput(buffer)
	t.Cleanup(func() { log.SetOutput(os.Stderr) })
	return buffer
}

func waitUntil(t *testing.T, what string, condition func() bool) {
	t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for !condition() {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
		time.Sleep(5 * time.Millisecond)
	}
}

func TestTimeoutCarriesCallIDAndAckedState(t *testing.T) {
	logs := captureLog(t)
	bridge := newBridge("secret")
	bridge.callTimeout = 200 * time.Millisecond
	unity, reader := startFakeUnity(t, bridge)

	replies := startLedgerCall(t, bridge, context.Background(), `{"name":"BakeLighting","arguments":{}}`)
	call := readUnityFrame(t, unity, reader)
	if call.Type != "call" {
		t.Fatalf("expected call frame, got %+v", call)
	}
	detach := readUnityFrame(t, unity, reader)
	if detach.Type != "detach" || detach.ID != call.ID || detach.Reason != "timeout" || !detach.AbortIfQueued {
		t.Fatalf("expected detach{timeout, abortIfQueued} for %s, got %+v", call.ID, detach)
	}
	writeUnityFrame(t, unity, wireMsg{Type: "detach_ack", ID: call.ID, State: "running"})

	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Code != -32001 {
		t.Fatalf("expected -32001, got %+v", reply)
	}
	data := reply.Error.Data
	if data.CallID != call.ID || data.CallState != "running" ||
		!strings.Contains(data.Detail, "callId: "+call.ID) ||
		!strings.Contains(data.Detail, "state: running (Unity is still executing it; the result will be kept)") ||
		!strings.Contains(data.Detail, "GetToolCallResult") ||
		!strings.HasPrefix(data.Detail, "Tool 'BakeLighting' did not complete within 200ms.") {
		t.Fatalf("timeout data lacks callId/state: %+v", data)
	}
	if !strings.Contains(data.Suggestions[0], "GetToolCallResult(callId)") {
		t.Fatalf("timeout suggestion does not point at GetToolCallResult: %v", data.Suggestions)
	}

	// The late result is dropped quietly: the fence in abandonedCalls absorbs it.
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: call.ID, OK: true, Text: "baked"})
	waitUntil(t, "late result absorbed", func() bool {
		bridge.mu.Lock()
		defer bridge.mu.Unlock()
		_, abandoned := bridge.abandonedCalls[call.ID]
		return !abandoned
	})
	bridge.mu.Lock()
	pending, waiters := len(bridge.pending), len(bridge.detachWaiters)
	bridge.mu.Unlock()
	if pending != 0 || waiters != 0 {
		t.Fatalf("left pending=%d detachWaiters=%d", pending, waiters)
	}
	if strings.Contains(logs.String(), "orphan result") {
		t.Fatalf("late result was logged as an orphan:\n%s", logs.String())
	}
}

func TestTimeoutWithoutAckReportsUnknown(t *testing.T) {
	bridge := newBridge("secret")
	bridge.callTimeout = 150 * time.Millisecond
	bridge.detachAckTimeout = 100 * time.Millisecond
	unity, reader := startFakeUnity(t, bridge)

	replies := startLedgerCall(t, bridge, context.Background(), `{"name":"BakeLighting","arguments":{}}`)
	call := readUnityFrame(t, unity, reader)
	if detach := readUnityFrame(t, unity, reader); detach.Type != "detach" {
		t.Fatalf("expected detach, got %+v", detach)
	}
	// An older Unity ignores the frame.
	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Data.CallID != call.ID || reply.Error.Data.CallState != "unknown" ||
		!strings.Contains(reply.Error.Data.Detail, "state: unknown (the Unity Editor did not report the call's state)") {
		t.Fatalf("expected state unknown without an ack, got %+v", reply.Error)
	}
	bridge.mu.Lock()
	defer bridge.mu.Unlock()
	if len(bridge.detachWaiters) != 0 {
		t.Fatalf("detach waiter leaked: %d", len(bridge.detachWaiters))
	}
}

func TestBridgeQueuedCallTimesOutCancelledAndIsNeverSent(t *testing.T) {
	bridge := newBridge("secret")
	bridge.callTimeout = 150 * time.Millisecond

	reply := awaitLedgerReply(t, startLedgerCall(t, bridge, context.Background(), `{"name":"DeleteAsset","arguments":{}}`))
	if reply.Error == nil || reply.Error.Code != -32001 || reply.Error.Data.CallState != "cancelled_before_start" ||
		reply.Error.Data.CallID == "" || !strings.Contains(reply.Error.Data.Detail, "re-running it is safe") {
		t.Fatalf("expected cancelled_before_start timeout, got %+v", reply.Error)
	}

	unity, reader := startFakeUnity(t, bridge)
	_ = unity.SetReadDeadline(time.Now().Add(300 * time.Millisecond))
	if line, err := reader.ReadString('\n'); err == nil {
		t.Fatalf("a call whose caller timed out was flushed on reconnect: %q", line)
	}
}

func TestDetachAfterSecondsRepliesEarlyWithoutAborting(t *testing.T) {
	logs := captureLog(t)
	bridge := newBridge("secret")
	unity, reader := startFakeUnity(t, bridge)

	started := time.Now()
	replies := startLedgerCall(t, bridge, context.Background(), `{"name":"BakeLighting","arguments":{"quality":2},"detachAfterSeconds":1}`)
	call := readUnityFrame(t, unity, reader)
	var forwarded map[string]json.RawMessage
	if err := json.Unmarshal(call.Args, &forwarded); err != nil {
		t.Fatalf("parse forwarded args: %v", err)
	}
	if _, ok := forwarded["detachAfterSeconds"]; ok || string(forwarded["name"]) != `"BakeLighting"` {
		t.Fatalf("detachAfterSeconds was forwarded to Unity: %s", call.Args)
	}
	detach := readUnityFrame(t, unity, reader)
	if detach.Type != "detach" || detach.ID != call.ID || detach.Reason != "detached" || detach.AbortIfQueued {
		t.Fatalf("expected detach{detached, abortIfQueued:false}, got %+v", detach)
	}
	writeUnityFrame(t, unity, wireMsg{Type: "detach_ack", ID: call.ID, State: "running"})

	reply := awaitLedgerReply(t, replies)
	if elapsed := time.Since(started); elapsed < 900*time.Millisecond {
		t.Fatalf("detached before detachAfterSeconds: %s", elapsed)
	}
	if reply.Error != nil || reply.Result == nil || reply.Result.IsError || len(reply.Result.Content) != 1 {
		t.Fatalf("expected a plain result, got %+v", reply)
	}
	text := reply.Result.Content[0].Text
	expected := detachedText("BakeLighting", call.ID, "running", 1)
	if text != expected || !strings.Contains(text, "callId: "+call.ID) || !strings.Contains(text, "waitSeconds:50") ||
		!strings.Contains(text, "cannot be interrupted") {
		t.Fatalf("unexpected detached text:\n%s", text)
	}

	// The call keeps its reservation fence until Unity's late result arrives.
	bridge.mu.Lock()
	_, abandoned := bridge.abandonedCalls[call.ID]
	bridge.mu.Unlock()
	if !abandoned {
		t.Fatal("detached call released its fence before its result")
	}
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: call.ID, OK: true, Text: "baked"})
	waitUntil(t, "late result after detach", func() bool {
		bridge.mu.Lock()
		defer bridge.mu.Unlock()
		_, abandoned := bridge.abandonedCalls[call.ID]
		return !abandoned
	})
	if strings.Contains(logs.String(), "orphan result") {
		t.Fatalf("late result after detach was logged as an orphan:\n%s", logs.String())
	}
}

func TestDetachedLeaseDrainWaitsForLateResult(t *testing.T) {
	bridge := newBridge("secret")
	unity, reader := startFakeUnity(t, bridge)
	replies := startLedgerCall(t, bridge, context.Background(), `{"name":"BakeLighting","arguments":{},"detachAfterSeconds":1}`)
	call := readUnityFrame(t, unity, reader)
	_ = readUnityFrame(t, unity, reader) // detach
	writeUnityFrame(t, unity, wireMsg{Type: "detach_ack", ID: call.ID, State: "running"})
	_ = awaitLedgerReply(t, replies)

	bridge.mu.Lock()
	bridge.lease = &unityLease{token: "t", timer: time.NewTimer(time.Hour)}
	bridge.drainLeaseLocked(bridge.lease, "test")
	stillDraining := bridge.lease != nil
	bridge.mu.Unlock()
	if !stillDraining {
		t.Fatal("lease drain finished while a detached call was still running in Unity")
	}
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: call.ID, OK: true, Text: "baked"})
	waitUntil(t, "lease drain after late result", func() bool {
		bridge.mu.Lock()
		defer bridge.mu.Unlock()
		return bridge.lease == nil
	})
}

func TestDetachAfterSecondsValidation(t *testing.T) {
	bridge := newBridge("secret")
	for _, value := range []string{`-1`, `111`, `1.5`, `"x"`, `null`} {
		reply := awaitLedgerReply(t, startLedgerCall(t, bridge, context.Background(),
			`{"name":"BakeLighting","arguments":{},"detachAfterSeconds":`+value+`}`))
		if reply.Error == nil || reply.Error.Code != -32602 ||
			!strings.Contains(reply.Error.Data.Detail, "detachAfterSeconds must be an integer between 0 and 110") {
			t.Fatalf("detachAfterSeconds=%s: expected -32602, got %+v", value, reply)
		}
	}
	bridge.mu.Lock()
	defer bridge.mu.Unlock()
	if len(bridge.pending) != 0 || len(bridge.queueWhenDown) != 0 {
		t.Fatal("an invalid detachAfterSeconds call was admitted")
	}
	if args, seconds, err := takeExecuteDetachSeconds(json.RawMessage(`{"name":"X","detachAfterSeconds":110.0}`)); err != nil || seconds != 110 ||
		strings.Contains(string(args), "detach") {
		t.Fatalf("110.0 should be accepted and stripped: %s %d %v", args, seconds, err)
	}
	if args, seconds, err := takeExecuteDetachSeconds(json.RawMessage(`{"name":"X"}`)); err != nil || seconds != 0 || string(args) != `{"name":"X"}` {
		t.Fatalf("an envelope without detachAfterSeconds changed: %s %d %v", args, seconds, err)
	}
}

func TestCanceledRequestSendsClientGone(t *testing.T) {
	bridge := newBridge("secret")
	unity, reader := startFakeUnity(t, bridge)
	ctx, cancel := context.WithCancel(context.Background())
	replies := startLedgerCall(t, bridge, ctx, `{"name":"BakeLighting","arguments":{}}`)
	call := readUnityFrame(t, unity, reader)
	cancel()
	detach := readUnityFrame(t, unity, reader)
	if detach.Type != "detach" || detach.ID != call.ID || detach.Reason != "client_gone" || detach.AbortIfQueued {
		t.Fatalf("expected detach{client_gone, abortIfQueued:false}, got %+v", detach)
	}
	if reply := awaitLedgerReply(t, replies); reply.Result != nil || reply.Error != nil {
		t.Fatalf("a canceled request was answered: %+v", reply)
	}
}

func TestCancelledBeforeStartAckReleasesFence(t *testing.T) {
	bridge := newBridge("secret")
	bridge.callTimeout = 150 * time.Millisecond
	unity, reader := startFakeUnity(t, bridge)

	replies := startLedgerCall(t, bridge, context.Background(), `{"name":"DeleteAsset","arguments":{}}`)
	call := readUnityFrame(t, unity, reader)
	_ = readUnityFrame(t, unity, reader) // detach
	writeUnityFrame(t, unity, wireMsg{Type: "detach_ack", ID: call.ID, State: "cancelled_before_start"})
	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Data.CallState != "cancelled_before_start" {
		t.Fatalf("expected cancelled_before_start, got %+v", reply.Error)
	}
	waitUntil(t, "fence released by the ack", func() bool {
		bridge.mu.Lock()
		defer bridge.mu.Unlock()
		return len(bridge.abandonedCalls) == 0
	})
}

func TestToolsListAdvertisesDetachAfterSeconds(t *testing.T) {
	encoded, err := json.Marshal(newBridge("secret").handleToolsList())
	if err != nil {
		t.Fatal(err)
	}
	var list struct {
		Tools []struct {
			Name        string
			Description string
			InputSchema struct {
				Properties map[string]struct {
					Type             string
					Minimum, Maximum *int
				}
			}
		}
	}
	if err := json.Unmarshal(encoded, &list); err != nil {
		t.Fatal(err)
	}
	for _, tool := range list.Tools {
		if tool.Name != "ExecuteUnityTool" {
			continue
		}
		property, ok := tool.InputSchema.Properties["detachAfterSeconds"]
		if !ok || property.Type != "integer" || property.Minimum == nil || *property.Minimum != 0 ||
			property.Maximum == nil || *property.Maximum != maxDetachAfterSeconds || !strings.Contains(tool.Description, "GetToolCallResult") {
			t.Fatalf("ExecuteUnityTool schema lacks detachAfterSeconds: %+v", tool)
		}
		return
	}
	t.Fatal("ExecuteUnityTool missing from tools/list")
}

func TestInterruptedCallDataCarriesCallID(t *testing.T) {
	// The ledger may still report the real outcome (Unity alive, connection replaced) or
	// cancelled_before_start (aborted while queued), so neither branch promises a state.
	for _, reason := range []string{"domain_reload", ""} {
		bridge := newBridge("secret")
		unity, reader := startFakeUnity(t, bridge)
		call := dispatchTestCall(t, bridge, reader, "RefreshAssetDatabase")
		if reason != "" {
			writeUnityFrame(t, unity, wireMsg{Type: "shutdown", Reason: reason})
		}
		_ = unity.Close()
		res := awaitResult(t, call)
		if res.ErrCode != errCodeInterrupted || res.CallID != call.ID || res.CallState != "unknown" ||
			!strings.Contains(res.Data, "callId: "+call.ID) ||
			!strings.Contains(res.Data, "GetToolCallResult', arguments:{callId:'"+call.ID+"'}") ||
			strings.Contains(res.Data, "lost_on_reload") {
			t.Fatalf("reason %q: -32003 data lacks the callId or promises a state: %+v", reason, res)
		}
		if failure := protocolToolFailure("RefreshAssetDatabase", res); failure.CallID != call.ID {
			t.Fatalf("reason %q: structured failure lacks the callId: %+v", reason, failure)
		}
	}
}

// Unity answers listener-thread targets without a ledger entry, so detaching one would leave a
// callId GetToolCallResult cannot resolve. Like InProc, the Bridge waits for the real answer.
func TestDetachAfterSecondsIgnoredForListenerThreadTargets(t *testing.T) {
	for _, target := range []string{"ExecuteUnityTool", "GetEditorState", "AnswerModalDialog", "GetJobResult", "readunitytoolresultpage"} {
		if target == "ExecuteUnityTool" {
			if answeredOffMainThread(target) || answeredOffMainThread("BakeLighting") {
				t.Fatal("main-thread targets must stay detachable")
			}
			continue
		}
		if !answeredOffMainThread(target) {
			t.Fatalf("%s is answered off the main thread", target)
		}
	}

	logs := captureLog(t)
	bridge := newBridge("secret")
	unity, reader := startFakeUnity(t, bridge)
	replies := startLedgerCall(t, bridge, context.Background(),
		`{"name":"GetToolCallResult","arguments":{"callId":"abc","waitSeconds":50},"detachAfterSeconds":1}`)
	call := readUnityFrame(t, unity, reader)
	if call.Type != "call" {
		t.Fatalf("expected call frame, got %+v", call)
	}
	_ = unity.SetReadDeadline(time.Now().Add(1500 * time.Millisecond))
	if line, err := reader.ReadString('\n'); err == nil {
		t.Fatalf("listener-thread target was detached: %s", line)
	}
	_ = unity.SetReadDeadline(time.Time{})
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: call.ID, OK: true, Text: "callId: abc\nstate: succeeded"})

	reply := awaitLedgerReply(t, replies)
	if reply.Error != nil || reply.Result == nil || reply.Result.IsError || len(reply.Result.Content) != 1 ||
		reply.Result.Content[0].Text != "callId: abc\nstate: succeeded" {
		t.Fatalf("expected Unity's own answer, got %+v", reply)
	}
	if strings.Contains(logs.String(), "orphan result") || strings.Contains(logs.String(), "detached call") {
		t.Fatalf("listener-thread call was detached:\n%s", logs.String())
	}
}

func TestTimeoutLimitMatchesInProcFormat(t *testing.T) {
	if got := formatCallLimit(callTimeout); got != "120000ms" {
		t.Fatalf("production timeout formats as %q, want 120000ms (ToolCallLedger.DescribeTimeout)", got)
	}
	if !strings.HasPrefix(timeoutData("BakeLighting", formatCallLimit(callTimeout), "id", "running"),
		"Tool 'BakeLighting' did not complete within 120000ms.") {
		t.Fatal("timeout data does not match the InProc wording")
	}
}
