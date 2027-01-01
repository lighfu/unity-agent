package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"math"
	"net"
	"net/http"
	"sort"
	"strings"
	"time"
	"unicode/utf8"
)

const (
	unityConnectionStatusTool = "GetUnityConnectionStatus"
	unityStatusMaxAge         = 3 * time.Second
	maxUnityStatusWaitSeconds = 50
)

// A unity_status frame reports what the editor knows independently of the tool queue.
type editorStatus struct {
	Status          string
	MainThreadAgeMS *int
	PlayMode        string
	Reason          string
}

type unityConnectionStatus struct {
	BridgeAlive      bool   `json:"bridgeAlive"`
	UnityConnected   bool   `json:"unityConnected"`
	Readiness        string `json:"readiness"`
	Reason           string `json:"reason,omitempty"`
	DisconnectReason string `json:"disconnectReason,omitempty"`
	StatusAgeMS      *int64 `json:"statusAgeMs,omitempty"`
	MainThreadAgeMS  *int   `json:"mainThreadAgeMs,omitempty"`
	PlayMode         string `json:"playMode,omitempty"`
	NextAction       string `json:"nextAction,omitempty"`
}

func (b *Bridge) noteUnityStatus(conn net.Conn, status editorStatus) {
	switch status.Status {
	case "ready", "starting", "compiling", "importing", "play_mode_transition", "dialog_wait", "busy", "unknown":
	default:
		return
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.unityConn == conn {
		b.unityStatus = status
		b.unityStatusAt = time.Now()
	}
}

func (b *Bridge) currentUnityConnectionStatus() unityConnectionStatus {
	b.mu.Lock()
	defer b.mu.Unlock()
	// A pending status wait is local and must also finish while the HTTP server drains.
	if b.ownerExited {
		return unityConnectionStatus{BridgeAlive: true, Readiness: "disconnected", DisconnectReason: "editor_quit"}
	}
	status := unityConnectionStatus{BridgeAlive: true, UnityConnected: b.unityConn != nil}
	if !status.UnityConnected {
		status.DisconnectReason = b.unityDisconnectReason
		switch b.unityDisconnectReason {
		case "":
			status.Readiness = "waiting_for_connection"
		case "domain_reload", "transport_closed":
			status.Readiness = "reconnecting"
		default:
			status.Readiness = "disconnected"
		}
		return status
	}

	if b.unityStatusAt.IsZero() {
		status.Readiness = "unknown"
		status.Reason = "Awaiting a Unity status report. Older editors may only support GetEditorState."
		return status
	}
	age := time.Since(b.unityStatusAt)
	ageMS := age.Milliseconds()
	status.StatusAgeMS = &ageMS
	if age >= unityStatusMaxAge {
		status.Readiness = "unknown"
		status.Reason = "Unity has stopped publishing current status."
		return status
	}
	status.Readiness = b.unityStatus.Status
	status.Reason = b.unityStatus.Reason
	status.MainThreadAgeMS = b.unityStatus.MainThreadAgeMS
	status.PlayMode = b.unityStatus.PlayMode
	if status.Readiness == "dialog_wait" {
		status.NextAction = "Use ExecuteUnityTool(GetEditorState) and ExecuteUnityTool(AnswerModalDialog, arguments={dryRun:true}) to inspect the dialog before choosing a button."
	}
	return status
}

// Sample only the Bridge's cached report. A domain reload can replace the connection
// while we wait, and serving this probe must never involve Unity's tool queue.
func (b *Bridge) waitForUnityConnectionStatus(ctx context.Context, wait time.Duration) unityConnectionStatus {
	if wait <= 0 {
		return b.currentUnityConnectionStatus()
	}
	ctx, cancel := context.WithTimeout(ctx, wait)
	defer cancel()
	tick := time.NewTicker(250 * time.Millisecond)
	defer tick.Stop()
	for {
		status := b.currentUnityConnectionStatus()
		switch status.Readiness {
		case "ready", "dialog_wait", "disconnected":
			return status
		}
		select {
		case <-ctx.Done():
			return b.currentUnityConnectionStatus()
		case <-tick.C:
		}
	}
}

func (b *Bridge) writeUnityConnectionStatus(w http.ResponseWriter, id json.RawMessage, ctx context.Context, wait time.Duration) {
	status, err := json.Marshal(b.waitForUnityConnectionStatus(ctx, wait))
	if err != nil {
		writeJSONRPCError(w, id, -32603, "Could not encode Unity connection status", err.Error())
		return
	}
	writeToolCallResult(w, id, callResult{OK: true, Text: string(status)}, unityConnectionStatusTool)
}

func unityStatusWait(raw json.RawMessage) (time.Duration, string) {
	raw = bytes.TrimSpace(raw)
	if len(raw) == 0 || bytes.Equal(raw, []byte("null")) {
		return 0, ""
	}
	var fields map[string]json.RawMessage
	if raw[0] != '{' || json.Unmarshal(raw, &fields) != nil {
		return 0, unityConnectionStatusTool + " arguments must be an object."
	}
	var seconds float64
	if value, ok := fields["waitSeconds"]; ok {
		if json.Unmarshal(value, &seconds) != nil || bytes.Equal(value, []byte("null")) ||
			seconds != math.Trunc(seconds) || seconds < 0 || seconds > maxUnityStatusWaitSeconds {
			return 0, fmt.Sprintf("waitSeconds must be an integer between 0 and %d.", maxUnityStatusWaitSeconds)
		}
		delete(fields, "waitSeconds")
	}
	if len(fields) != 0 {
		return 0, unknownStatusArguments(fields)
	}
	return time.Duration(seconds) * time.Second, ""
}

// Match Unity's unknown-argument errors (#35). Sort, cut at 96 runes and list at most five.
func unknownStatusArguments(fields map[string]json.RawMessage) string {
	keys := make([]string, 0, len(fields))
	for key := range fields {
		keys = append(keys, key)
	}
	sort.Strings(keys)
	const maxListed, maxKeyRunes = 5, 96
	quoted := make([]string, 0, maxListed)
	for i, key := range keys {
		if i == maxListed {
			break
		}
		if utf8.RuneCountInString(key) > maxKeyRunes {
			key = string([]rune(key)[:maxKeyRunes]) + "…"
		}
		quoted = append(quoted, "'"+key+"'")
	}
	list := strings.Join(quoted, ", ")
	if len(keys) > maxListed {
		list += fmt.Sprintf(", and %d more", len(keys)-maxListed)
	}
	noun := "an unknown argument"
	if len(keys) > 1 {
		noun = "unknown arguments"
	}
	return fmt.Sprintf("%s received %s %s. Accepted: waitSeconds.", unityConnectionStatusTool, noun, list)
}
