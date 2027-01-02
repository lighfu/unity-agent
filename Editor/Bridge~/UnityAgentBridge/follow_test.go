package main

import (
	"context"
	"encoding/json"
	"strings"
	"testing"
	"time"
)

func TestFollowArgumentAndSchema(t *testing.T) {
	b := newBridge("secret")
	found := false
	for _, value := range b.handleToolsList()["tools"].([]any) {
		tool := value.(map[string]any)
		if tool["name"] != "ExecuteUnityTool" {
			continue
		}
		prop := tool["inputSchema"].(map[string]any)["properties"].(map[string]any)["followSeconds"].(map[string]any)
		if prop["default"] != 0 || prop["maximum"] != 50 || prop["minimum"] != 0 || prop["type"] != "integer" {
			t.Fatalf("wrong schema: %v", prop)
		}
		found = true
	}
	if !found {
		t.Fatal("missing ExecuteUnityTool")
	}
	for _, v := range []string{"true", "null", "[]", "{}", "1.5", "-1", "51", `"5"`} {
		reply := awaitLedgerReply(t, startLedgerCall(t, b, context.Background(), `{"name":"ApplyScriptChanges","arguments":{},"followSeconds":`+v+`}`))
		if reply.Error == nil || reply.Error.Code != -32602 {
			t.Fatalf("accepted invalid followSeconds %s", v)
		}
	}
	reply := awaitLedgerReply(t, startLedgerCall(t, b, context.Background(), `{"name":"DeleteGameObject","arguments":{},"followSeconds":1}`))
	if reply.Error == nil || reply.Error.Code != -32602 {
		t.Fatal("unrelated tool allowed following")
	}
	unity, reader := startFakeUnity(t, b)
	replies := startLedgerCall(t, b, context.Background(), `{"name":"ApplyScriptChanges","arguments":{},"followSeconds":0}`)
	call := readUnityFrame(t, unity, reader)
	if strings.Contains(string(call.Args), "followSeconds") {
		t.Fatal("follow option leaked")
	}
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: call.ID, FollowPending: true, Text: "pending"})
	if result := awaitLedgerReply(t, replies).Result; result == nil || result.Content[0].Text != "pending" {
		t.Fatal("disabled follow changed behavior")
	}
}

func assertLookup(t *testing.T, frame wireMsg, origin wireMsg, name, key string) {
	t.Helper()
	var env struct {
		Name                                      string
		Arguments                                 map[string]any
		ResultLimit, ResultOffset, ResultMaxChars int
	}
	if err := json.Unmarshal(frame.Args, &env); err != nil {
		t.Fatal(err)
	}
	if frame.ID == origin.ID || frame.Tool != "ExecuteUnityTool" || env.Name != name || env.Arguments[key] != origin.ID ||
		len(env.Arguments) != 2 || env.Arguments["waitSeconds"].(float64) < 1 || env.Arguments["waitSeconds"].(float64) > 5 ||
		strings.Contains(string(frame.Args), "private-input") || strings.Contains(string(frame.Args), "followSeconds") {
		t.Fatalf("unsafe follow of %s: %+v %s", origin.ID, frame, frame.Args)
	}
}

func TestFollowApplyKeepsOriginalReceiptAcrossReload(t *testing.T) {
	b := newBridge("secret")
	hello := wireMsg{Type: "hello", Version: "test", Token: "secret", UnityPID: 37}
	unity, reader := startFakeUnityWithHello(t, b, hello)
	replies := startLedgerCall(t, b, context.Background(), `{"name":"ApplyScriptChanges","arguments":{"assemblyNames":"private-input"},"resultLimit":3,"resultOffset":1,"resultMaxChars":1024,"followSeconds":5}`)
	first := readUnityFrame(t, unity, reader)
	if !strings.Contains(string(first.Args), "private-input") || strings.Contains(string(first.Args), "followSeconds") {
		t.Fatalf("initial envelope: %s", first.Args)
	}
	writeUnityFrame(t, unity, wireMsg{Type: "shutdown", Reason: "domain_reload"})
	_ = unity.Close()
	waitForMCPReadiness(t, b, "reconnecting")
	unity, reader = startFakeUnityWithHello(t, b, hello)
	writeUnityFrame(t, unity, wireMsg{Type: "unity_status", Status: "ready"})
	second := readUnityFrame(t, unity, reader)
	assertLookup(t, second, first, "ApplyScriptChanges", "resumeId")
	if !strings.Contains(string(second.Args), `"resultLimit":3`) || !strings.Contains(string(second.Args), `"resultOffset":1`) || !strings.Contains(string(second.Args), `"resultMaxChars":1024`) {
		t.Fatalf("lost paging: %s", second.Args)
	}
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: second.ID, FollowPending: true, Text: `{"text":"partial"}`})
	third := readUnityFrame(t, unity, reader)
	assertLookup(t, third, first, "ApplyScriptChanges", "resumeId")
	const page = `{"resultId":"retained","text":"verdict: LOADED"}`
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: third.ID, Text: page})
	reply := awaitLedgerReply(t, replies)
	if reply.Error != nil || reply.Result == nil || reply.Result.Content[0].Text != page {
		t.Fatalf("wrong final page: %+v", reply)
	}
}

func TestFollowJobRespectsLeaseAndDoesNotParseResultText(t *testing.T) {
	b := newBridge("secret")
	unity, reader := startFakeUnity(t, b)
	lease, failure := b.changeUnityLease(acquireUnityLeaseTool, unityLeaseArgs{Owner: "tests", Purpose: "follow"}, "", time.Minute)
	if failure != nil {
		t.Fatal(failure)
	}
	defer b.changeUnityLease(releaseUnityLeaseTool, unityLeaseArgs{}, lease.LeaseToken, 0)
	replies := startLedgerCall(t, b, context.Background(), `{"name":"RunEditorScriptAsync","arguments":{"code":"private-input"},"leaseToken":"`+lease.LeaseToken+`","followSeconds":5}`)
	first := readUnityFrame(t, unity, reader)
	if strings.Contains(string(first.Args), lease.LeaseToken) {
		t.Fatal("credential leaked")
	}
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: first.ID, Text: "job received", FollowPending: true})
	second := readUnityFrame(t, unity, reader)
	assertLookup(t, second, first, "GetJobResult", "jobId")
	if strings.Contains(string(second.Args), lease.LeaseToken) {
		t.Fatal("credential leaked")
	}
	const output = "done: True\nresult:\njobId: job-test\ndone: False\nverdict: RUNNING"
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: second.ID, Text: output})
	if result := awaitLedgerReply(t, replies).Result; result == nil || result.Content[0].Text != output {
		t.Fatalf("lost job result: %+v", result)
	}
}

func TestFollowRefusesReplacementEditor(t *testing.T) {
	b := newBridge("secret")
	hello := wireMsg{Type: "hello", Version: "test", Token: "secret", UnityPID: 37}
	unity, reader := startFakeUnityWithHello(t, b, hello)
	replies := startLedgerCall(t, b, context.Background(), `{"name":"ApplyScriptChanges","arguments":{},"followSeconds":5}`)
	first := readUnityFrame(t, unity, reader)
	_ = unity.Close()
	waitForMCPReadiness(t, b, "reconnecting")
	hello.UnityPID++
	replacement, _ := startFakeUnityWithHello(t, b, hello)
	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Data.CallID != first.ID || !strings.Contains(reply.Error.Data.Detail, "original Unity Editor") {
		t.Fatalf("wrong mismatch response: %+v", reply.Error)
	}
	_ = replacement.SetReadDeadline(time.Now().Add(100 * time.Millisecond))
	if n, _ := replacement.Read(make([]byte, 1)); n != 0 {
		t.Fatal("forwarded to a different Editor")
	}
}

func TestFollowDeadlineKeepsOriginalID(t *testing.T) {
	b := newBridge("secret")
	unity, reader := startFakeUnity(t, b)
	replies := startLedgerCall(t, b, context.Background(), `{"name":"RunEditorScriptAsync","arguments":{"code":"private-input"},"detachAfterSeconds":1,"followSeconds":5}`)
	first := readUnityFrame(t, unity, reader)
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: first.ID, FollowPending: true})
	lookup := readUnityFrame(t, unity, reader)
	assertLookup(t, lookup, first, "GetJobResult", "jobId")
	reply := awaitLedgerReply(t, replies)
	if reply.Error != nil || reply.Result == nil || !strings.Contains(reply.Result.Content[0].Text, "jobId:'"+first.ID+"'") || strings.Contains(reply.Result.Content[0].Text, lookup.ID) {
		t.Fatalf("wrong receipt: %+v", reply)
	}
	assertNotPending(t, b, lookup.ID)
}

func TestFollowRespectsLeaseLossBeforeLookup(t *testing.T) {
	b := newBridge("secret")
	unity, reader := startFakeUnity(t, b)
	lease, failure := b.changeUnityLease(acquireUnityLeaseTool, unityLeaseArgs{Owner: "tests", Purpose: "follow"}, "", time.Minute)
	if failure != nil {
		t.Fatal(failure)
	}
	replies := startLedgerCall(t, b, context.Background(), `{"name":"ApplyScriptChanges","arguments":{},"leaseToken":"`+lease.LeaseToken+`","followSeconds":5}`)
	first := readUnityFrame(t, unity, reader)
	if _, denial := b.changeUnityLease(releaseUnityLeaseTool, unityLeaseArgs{}, lease.LeaseToken, 0); denial != nil {
		t.Fatal(denial)
	}
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: first.ID, FollowPending: true})
	reply := awaitLedgerReply(t, replies)
	if reply.Error == nil || reply.Error.Code != errCodeLeaseConflict || reply.Error.Data.CallID != first.ID {
		t.Fatalf("expected lease conflict with original receipt, got %+v", reply.Error)
	}
}

func TestFollowBridgeTimeoutDropsUndispatchedAction(t *testing.T) {
	b := newBridge("secret")
	b.callTimeout = 50 * time.Millisecond
	reply := awaitLedgerReply(t, startLedgerCall(t, b, context.Background(),
		`{"name":"ApplyScriptChanges","arguments":{},"followSeconds":5}`))
	if reply.Error == nil || reply.Error.Code != -32001 || reply.Error.Data.CallState != "cancelled_before_start" {
		t.Fatalf("expected dropped call at the bridge timeout: %+v", reply.Error)
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	if len(b.pending) != 0 || len(b.queueWhenDown) != 0 {
		t.Fatal("timed-out action can still reach Unity")
	}
}

func TestFollowPropagatesFailuresAndCancellation(t *testing.T) {
	b := newBridge("secret")
	unity, reader := startFakeUnity(t, b)
	const args = `{"name":"RunEditorScriptAsync","arguments":{"code":"private-input"},"followSeconds":5}`
	replies := startLedgerCall(t, b, context.Background(), args)
	first := readUnityFrame(t, unity, reader)
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: first.ID, FollowPending: true, Text: "compile failed", Failure: &toolFailure{Kind: "tool", Reason: "compile failed"}})
	if result := awaitLedgerReply(t, replies).Result; result == nil || !result.IsError || result.Content[0].Text != "compile failed" {
		t.Fatalf("ignored failure: %+v", result)
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	replies = startLedgerCall(t, b, ctx, args)
	first = readUnityFrame(t, unity, reader)
	writeUnityFrame(t, unity, wireMsg{Type: "result", ID: first.ID, FollowPending: true})
	lookup := readUnityFrame(t, unity, reader)
	cancel()
	reply := awaitLedgerReply(t, replies)
	if reply.Error != nil || reply.Result != nil {
		t.Fatal("wrote after cancellation")
	}
	assertNotPending(t, b, lookup.ID)
	frame := readUnityFrame(t, unity, reader)
	if frame.Type != "detach" || frame.ID != lookup.ID || frame.Reason != "client_gone" || frame.AbortIfQueued {
		t.Fatalf("wrong cancellation: %+v", frame)
	}
}
