package main

import (
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"strings"
	"testing"
	"time"
)

func TestBridgeReadinessThroughEditorReload(t *testing.T) {
	bridge := newBridge("secret")
	list := postStatusTestRPC(bridge, `{"jsonrpc":"2.0","id":1,"method":"tools/list"}`)
	if !strings.Contains(list.Body.String(), `"name":"GetUnityConnectionStatus"`) {
		t.Fatalf("readiness tool is missing from tools/list: %s", list.Body.String())
	}
	initial := getStatusThroughMCP(t, bridge)
	if !initial.BridgeAlive || initial.UnityConnected || initial.Readiness != "waiting_for_connection" {
		t.Fatalf("unexpected initial status: %+v", initial)
	}

	unity, _ := startFakeUnity(t, bridge)
	// The editor can track a compilation event while its main thread has stopped ticking.
	// A fresh report can still describe that event despite an old main-thread sample.
	age := 12000
	if err := bridge.writeUnityMsg(unity, wireMsg{
		Type: "unity_status", Status: "compiling", MainThreadAgeMS: &age, PlayMode: "edit", Reason: "Unity is compiling scripts.",
	}); err != nil {
		t.Fatal(err)
	}
	compiling := waitForMCPReadiness(t, bridge, "compiling")
	if !compiling.UnityConnected || compiling.PlayMode != "edit" || compiling.MainThreadAgeMS == nil || *compiling.MainThreadAgeMS != age || compiling.Reason == "" {
		t.Fatalf("incomplete compiling status: %+v", compiling)
	}

	if err := bridge.writeUnityMsg(unity, wireMsg{Type: "unity_status", Status: "dialog_wait"}); err != nil {
		t.Fatal(err)
	}
	dialog := waitForMCPReadiness(t, bridge, "dialog_wait")
	for _, hint := range []string{"GetEditorState", "AnswerModalDialog", "dryRun:true"} {
		if !strings.Contains(dialog.NextAction, hint) {
			t.Fatalf("readiness tool should tell callers how to inspect the dialog, missing %q in %q", hint, dialog.NextAction)
		}
	}

	if err := bridge.writeUnityMsg(unity, wireMsg{Type: "shutdown", Reason: "domain_reload"}); err != nil {
		t.Fatal(err)
	}
	_ = unity.Close()
	reloading := waitForMCPReadiness(t, bridge, "reconnecting")
	if !reloading.BridgeAlive || reloading.UnityConnected || reloading.DisconnectReason != "domain_reload" || reloading.StatusAgeMS != nil {
		t.Fatalf("unexpected status while reloading: %+v", reloading)
	}
	bridge.mu.Lock()
	pendingCalls, queuedCalls := len(bridge.pending), len(bridge.queueWhenDown)
	bridge.mu.Unlock()
	if pendingCalls != 0 || queuedCalls != 0 {
		t.Fatalf("status probe reached Unity's queue: pending=%d queued=%d", pendingCalls, queuedCalls)
	}

	unity, _ = startFakeUnity(t, bridge)
	unknown := waitForMCPReadiness(t, bridge, "unknown")
	if !unknown.UnityConnected || unknown.DisconnectReason != "" || unknown.StatusAgeMS != nil {
		t.Fatalf("received an old observation after reconnect: %+v", unknown)
	}
	if err := bridge.writeUnityMsg(unity, wireMsg{Type: "unity_status", Status: "ready"}); err != nil {
		t.Fatal(err)
	}
	ready := waitForMCPReadiness(t, bridge, "ready")
	if !ready.UnityConnected || ready.StatusAgeMS == nil {
		t.Fatalf("incomplete ready status: %+v", ready)
	}

	bridge.mu.Lock()
	bridge.unityStatusAt = time.Now().Add(-unityStatusMaxAge)
	bridge.mu.Unlock()
	stale := getStatusThroughMCP(t, bridge)
	if !stale.UnityConnected || stale.Readiness != "unknown" || stale.StatusAgeMS == nil || *stale.StatusAgeMS < unityStatusMaxAge.Milliseconds() {
		t.Fatalf("stale status should not report ready: %+v", stale)
	}
}

func postStatusTestRPC(bridge *Bridge, payload string) *httptest.ResponseRecorder {
	req := httptest.NewRequest(http.MethodPost, "/mcp", strings.NewReader(payload))
	req.Header.Set("Authorization", "Bearer secret")
	req.Header.Set("Accept", "application/json, text/event-stream")
	rec := httptest.NewRecorder()
	bridge.handleMCP(rec, req)
	return rec
}

func getStatusThroughMCP(t *testing.T, bridge *Bridge) unityConnectionStatus {
	t.Helper()
	rec := postStatusTestRPC(bridge, `{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"GetUnityConnectionStatus","arguments":{}}}`)
	return decodeStatus(t, rec)
}

func decodeStatus(t *testing.T, rec *httptest.ResponseRecorder) unityConnectionStatus {
	t.Helper()
	var reply struct {
		Result struct {
			Content []struct{ Text string }
		}
	}
	if err := json.Unmarshal(rec.Body.Bytes(), &reply); err != nil || len(reply.Result.Content) != 1 {
		t.Fatalf("invalid readiness result: %s (%v)", rec.Body.String(), err)
	}
	var status unityConnectionStatus
	if err := json.Unmarshal([]byte(reply.Result.Content[0].Text), &status); err != nil {
		t.Fatalf("invalid readiness payload: %s (%v)", rec.Body.String(), err)
	}
	return status
}

func waitForMCPReadiness(t *testing.T, bridge *Bridge, readiness string) unityConnectionStatus {
	t.Helper()
	deadline := time.Now().Add(2 * time.Second)
	for {
		status := getStatusThroughMCP(t, bridge)
		if status.Readiness == readiness {
			return status
		}
		if time.Now().After(deadline) {
			t.Fatalf("expected readiness %q, got %+v", readiness, status)
		}
		time.Sleep(time.Millisecond)
	}
}

func TestUnityConnectionStatusRejectsUnknownArguments(t *testing.T) {
	bridge := newBridge("secret")
	call := func(arguments string) *httptest.ResponseRecorder {
		params := `{"name":"GetUnityConnectionStatus"`
		if arguments != "" {
			params += `,"arguments":` + arguments
		}
		return postStatusTestRPC(bridge, `{"jsonrpc":"2.0","id":1,"method":"tools/call","params":`+params+`}}`)
	}
	type rpcReply struct {
		Result *struct {
			Content []struct{ Text string }
		}
		Error *struct {
			Code    int
			Message string
			Data    struct {
				Tool        string
				Suggestions []string
			}
		}
	}
	decode := func(rec *httptest.ResponseRecorder) rpcReply {
		t.Helper()
		var reply rpcReply
		if err := json.Unmarshal(rec.Body.Bytes(), &reply); err != nil {
			t.Fatalf("invalid reply: %s (%v)", rec.Body.String(), err)
		}
		return reply
	}

	rejected := decode(call(`{"x":1}`))
	if rejected.Error == nil || rejected.Error.Code != -32602 || !strings.Contains(rejected.Error.Message, "unknown argument 'x'") ||
		!strings.Contains(rejected.Error.Message, "Accepted: waitSeconds") || rejected.Error.Data.Tool != unityConnectionStatusTool {
		t.Fatalf("unknown argument was not rejected: %+v", rejected)
	}
	// The hint must not send the caller to Unity's DescribeUnityTool, which does not know this
	// Bridge-local tool and is unreachable in the very case this tool exists for.
	if len(rejected.Error.Data.Suggestions) != 1 || !strings.Contains(rejected.Error.Data.Suggestions[0], "waitSeconds") ||
		strings.Contains(strings.Join(rejected.Error.Data.Suggestions, " "), "DescribeUnityTool") {
		t.Fatalf("rejection carries a misleading suggestion: %+v", rejected.Error.Data.Suggestions)
	}
	notObject := decode(call(`[1]`))
	if notObject.Error == nil || notObject.Error.Code != -32602 || !strings.Contains(notObject.Error.Message, "must be an object") {
		t.Fatalf("non-object arguments were not rejected: %+v", notObject)
	}
	long := strings.Repeat("k", 30000)
	many := `{"` + long + `":1,"a":1,"b":1,"c":1,"d":1,"e":1,"f":1}`
	bounded := decode(call(many))
	if bounded.Error == nil || bounded.Error.Code != -32602 || strings.Contains(bounded.Error.Message, strings.Repeat("k", 97)) ||
		!strings.Contains(bounded.Error.Message, "and 2 more") {
		t.Fatalf("unknown-argument message is not bounded: %.300s", bounded.Error.Message)
	}
	for _, arguments := range []string{`{}`, `null`, "", `{"waitSeconds":0}`} {
		ok := decode(call(arguments))
		if ok.Error != nil || ok.Result == nil || len(ok.Result.Content) != 1 {
			t.Fatalf("arguments %q should be accepted: %+v", arguments, ok)
		}
	}
	for _, value := range []string{`null`, `true`, `"1"`, `[]`, `{}`, `-1`, `1.5`, `51`, `1e999`} {
		bad := decode(call(`{"waitSeconds":` + value + `}`))
		if bad.Error == nil || bad.Error.Code != -32602 || !strings.Contains(bad.Error.Message, "waitSeconds") {
			t.Fatalf("invalid waitSeconds %q: %+v", value, bad)
		}
	}
	mixed := decode(call(`{"waitSeconds":1,"wait":1}`))
	if mixed.Error == nil || mixed.Error.Code != -32602 || !strings.Contains(mixed.Error.Message, "unknown argument 'wait'") {
		t.Fatalf("ignored extra argument: %+v", mixed)
	}
}

func TestUnityConnectionStatusWaitSchema(t *testing.T) {
	for _, raw := range newBridge("secret").handleToolsList()["tools"].([]any) {
		tool := raw.(map[string]any)
		if tool["name"] != unityConnectionStatusTool {
			continue
		}
		schema := tool["inputSchema"].(map[string]any)
		wait := schema["properties"].(map[string]any)["waitSeconds"].(map[string]any)
		if schema["additionalProperties"] != false || wait["type"] != "integer" ||
			wait["minimum"] != 0 || wait["maximum"] != 50 || wait["default"] != 0 {
			t.Fatalf("wrong status schema: %#v", schema)
		}
		return
	}
	t.Fatal("missing connection status tool")
}

func TestUnityConnectionStatusWaitAcrossReload(t *testing.T) {
	bridge := newBridge("secret")
	bridge.unityDisconnectReason = "domain_reload"
	done := make(chan *httptest.ResponseRecorder, 1)
	go func() {
		done <- postStatusTestRPC(bridge, `{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"GetUnityConnectionStatus","arguments":{"waitSeconds":50}}}`)
	}()
	select {
	case rec := <-done:
		t.Fatalf("returned while reconnecting: %s", rec.Body)
	case <-time.After(50 * time.Millisecond):
	}
	unity, _ := startFakeUnity(t, bridge)
	if err := bridge.writeUnityMsg(unity, wireMsg{Type: "unity_status", Status: "ready"}); err != nil {
		t.Fatal(err)
	}
	select {
	case rec := <-done:
		if s := decodeStatus(t, rec); !s.UnityConnected || s.Readiness != "ready" {
			t.Fatalf("wrong status after reconnect: %+v", s)
		}
	case <-time.After(2 * time.Second):
		t.Fatal("wait did not end when Unity was ready")
	}
	bridge.mu.Lock()
	defer bridge.mu.Unlock()
	if len(bridge.queueWhenDown) != 0 || len(bridge.pending) != 0 {
		t.Fatal("waiting probe entered the Unity queue")
	}
}

func TestUnityConnectionStatusWaitDeadlineAndCancellation(t *testing.T) {
	bridge := newBridge("secret")
	start := time.Now()
	rec := postStatusTestRPC(bridge, `{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"GetUnityConnectionStatus","arguments":{"waitSeconds":1}}}`)
	if s := decodeStatus(t, rec); s.Readiness != "waiting_for_connection" || time.Since(start) < 950*time.Millisecond {
		t.Fatalf("wait should return the current status at the deadline: %+v", s)
	}
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	start = time.Now()
	bridge.waitForUnityConnectionStatus(ctx, 5*time.Second)
	if time.Since(start) > time.Second {
		t.Fatal("cancelled request continued waiting")
	}
}

func TestUnityConnectionStatusWaitStopsForDialogOrShutdown(t *testing.T) {
	bridge := newBridge("secret")
	unity, _ := startFakeUnity(t, bridge)
	if err := bridge.writeUnityMsg(unity, wireMsg{Type: "unity_status", Status: "dialog_wait"}); err != nil {
		t.Fatal(err)
	}
	waitForMCPReadiness(t, bridge, "dialog_wait")
	start := time.Now()
	s := bridge.waitForUnityConnectionStatus(context.Background(), 3*time.Second)
	if s.Readiness != "dialog_wait" || s.NextAction == "" || time.Since(start) > time.Second {
		t.Fatalf("wait did not surface the dialog: %+v", s)
	}
	if err := bridge.writeUnityMsg(unity, wireMsg{Type: "shutdown", Reason: "disabled"}); err != nil {
		t.Fatal(err)
	}
	_ = unity.Close()
	waitForMCPReadiness(t, bridge, "disconnected")
	start = time.Now()
	s = bridge.waitForUnityConnectionStatus(context.Background(), 3*time.Second)
	if s.DisconnectReason != "disabled" || time.Since(start) > time.Second {
		t.Fatalf("wait did not surface the shutdown: %+v", s)
	}
}

func TestUnityConnectionStatusWaitStopsWhenOwnerExits(t *testing.T) {
	bridge := newBridge("secret")
	bridge.unityDisconnectReason = "transport_closed"
	done := make(chan *httptest.ResponseRecorder, 1)
	go func() {
		done <- postStatusTestRPC(bridge, `{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"GetUnityConnectionStatus","arguments":{"waitSeconds":5}}}`)
	}()
	waitUntil(t, "status request in flight", func() bool {
		bridge.mu.Lock()
		defer bridge.mu.Unlock()
		return bridge.mcpClientCount > 0
	})
	bridge.failCallsForOwnerExit()
	select {
	case rec := <-done:
		s := decodeStatus(t, rec)
		if s.UnityConnected || s.Readiness != "disconnected" || s.DisconnectReason != "editor_quit" {
			t.Fatalf("did not report owner exit: %+v", s)
		}
	case <-time.After(ownerExitDrainTimeout):
		t.Fatal("status request outlived the shutdown drain")
	}
}
