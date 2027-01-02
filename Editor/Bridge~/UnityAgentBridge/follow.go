package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"math"
	"strings"
	"time"
)

var errFollowEditorChanged = errors.New("the original Unity Editor is no longer connected")

func takeExecuteFollowSeconds(args json.RawMessage) (json.RawMessage, int, error) {
	var fields map[string]json.RawMessage
	if json.Unmarshal(args, &fields) != nil || fields["followSeconds"] == nil {
		return args, 0, nil
	}
	var n *float64
	if json.Unmarshal(fields["followSeconds"], &n) != nil || n == nil || *n != math.Trunc(*n) || *n < 0 || *n > clientWaitCapSeconds {
		return args, 0, fmt.Errorf("followSeconds must be an integer between 0 and %d.", clientWaitCapSeconds)
	}
	if *n > 0 {
		target := effectiveToolName("ExecuteUnityTool", args)
		if !strings.EqualFold(target, "ApplyScriptChanges") && !strings.EqualFold(target, "RunEditorScriptAsync") {
			return args, 0, errors.New("followSeconds is supported only for ApplyScriptChanges and RunEditorScriptAsync.")
		}
	}
	delete(fields, "followSeconds")
	clean, err := json.Marshal(fields)
	return clean, int(*n), err
}

// A lookup is a new MCP call with its own transport ID and current lease check.
// Never forward code, import options, or 'last' from the original request.
func scriptLookup(origin *pendingCall, target string, seconds int) *pendingCall {
	name, key := "ApplyScriptChanges", "resumeId"
	if strings.EqualFold(target, "RunEditorScriptAsync") {
		name, key = "GetJobResult", "jobId"
	}
	var fields map[string]json.RawMessage
	_ = json.Unmarshal(origin.Args, &fields)
	args := map[string]any{"name": name, "arguments": map[string]any{key: origin.ID, "waitSeconds": seconds}}
	for _, k := range []string{"resultOffset", "resultLimit", "resultMaxChars"} {
		if v := fields[k]; v != nil {
			args[k] = v
		}
	}
	raw, _ := json.Marshal(args)
	return &pendingCall{ID: generateID(), Tool: "ExecuteUnityTool", Args: raw, Created: time.Now(), Response: make(chan callResult, 1), Context: origin.Context, FollowOf: origin}
}

// followSeconds bounds the whole operation, including the initial dispatch. A follow
// deadline is a detach, not permission to abort a running script or repeat the import.
func (b *Bridge) followScriptCall(origin *pendingCall, target, token string, followSecs, detachSecs int) callResult {
	if detachSecs > 0 && detachSecs < followSecs {
		followSecs = detachSecs
	}
	budget := time.Duration(followSecs) * time.Second
	timedOut := b.callTimeout <= budget
	if timedOut {
		budget = b.callTimeout
	}
	deadline := origin.Created.Add(budget)
	ctx, cancel := context.WithDeadline(origin.Context, deadline)
	defer cancel()
	origin.Context = ctx
	call := origin
	for {
		res, stopped := b.followStep(call, token, timedOut)
		if stopped {
			return stoppedFollow(origin, target, res.CallState, followSecs, timedOut, b.callTimeout)
		}
		// Only an interrupted, dispatched call or an explicit pending frame warrants
		// a lookup. Never interpret script output or a page fragment as a command.
		interrupted := res.ErrCode == errCodeInterrupted && res.CallID != "" && origin.DispatchedPID > 0
		if !interrupted && (!res.OK || res.Failure != nil || !res.FollowPending) {
			if call != origin && !res.OK && res.Failure == nil && res.ErrCode != errCodeInterrupted {
				res.CallID = origin.ID
				res.Data += "\nOriginal callId: " + origin.ID + ". " + interruptedCallHint(target, origin.ID)
			}
			return res
		}
		// A reload-pending ApplyScriptChanges may reply immediately until the domain
		// actually switches. Limit that loop; jobs can start their long poll at once.
		if interrupted || call != origin || strings.EqualFold(target, "ApplyScriptChanges") {
			select {
			case <-ctx.Done():
				return stoppedFollow(origin, target, "unknown", followSecs, timedOut, b.callTimeout)
			case <-time.After(250 * time.Millisecond):
			}
		}
		remaining := time.Until(deadline)
		if remaining <= 0 {
			return stoppedFollow(origin, target, "unknown", followSecs, timedOut, b.callTimeout)
		}
		call = scriptLookup(origin, target, int(math.Ceil(remaining.Seconds())))
	}
}

// followStep uses normal admission, dispatch, reconnect, and late-result fencing.
// When the client goes away there is no background polling.
func (b *Bridge) followStep(call *pendingCall, token string, timedOut bool) (result callResult, stopped bool) {
	ctx := call.Context
	if ctx.Err() != nil {
		return callResult{CallState: "cancelled_before_start"}, true
	}
	if denial := b.admitUnityCall(call, token); denial != nil {
		return *denial, false
	}
	if err := b.dispatchToUnity(call); err != nil && b.cancelPendingCall(call) {
		if ctx.Err() != nil {
			return callResult{CallState: "cancelled_before_start"}, true
		}
		return callResult{ErrCode: -32603, Error: "Dispatch failed", Data: err.Error()}, false
	}
	select {
	case res := <-call.Response:
		return res, false
	case <-ctx.Done():
		if !b.cancelPendingCall(call) {
			// The sender has already removed this call and owns the buffered result.
			return <-call.Response, false
		}
		if call.DispatchedOn == nil {
			return callResult{CallState: "cancelled_before_start"}, true
		}
		reason, abort := "detached", false
		if errors.Is(ctx.Err(), context.Canceled) {
			reason = "client_gone"
		} else if timedOut {
			reason, abort = "timeout", true
		}
		go b.detachFromUnity(call, reason, abort, false)
		return callResult{CallState: "unknown"}, true
	}
}

func stoppedFollow(origin *pendingCall, target, state string, seconds int, timedOut bool, timeout time.Duration) callResult {
	// An undelivered lookup says nothing about whether the original action started.
	if origin.DispatchedOn != nil {
		state = "unknown"
	}
	hint := interruptedCallHint(target, origin.ID)
	if state == "cancelled_before_start" {
		hint = "Unity was not connected. The call was dropped before it started."
	}
	if timedOut {
		return callResult{ErrCode: -32001, Error: "Timeout", CallID: origin.ID, CallState: state, Data: timeoutData(target, formatCallLimit(timeout), origin.ID, state) + "\n" + hint}
	}
	text := fmt.Sprintf("callId: %s\ntool: %s\nstate: %s\ndetachedAfterSeconds: %d\n%s", origin.ID, target, state, seconds, hint)
	res := callResult{OK: true, Text: text, CallID: origin.ID, CallState: state}
	if state == "cancelled_before_start" {
		res.Failure = &toolFailure{Kind: "tool", Tool: target, Reason: hint, CallID: origin.ID, CallState: state, Suggestions: []string{"Check GetUnityConnectionStatus before trying again."}}
	}
	return res
}
