// UnityAgentBridge — Out-of-process MCP HTTP endpoint that survives Unity domain reloads.
//
// Architecture:
//
//	┌─────────────┐    HTTP POST   ┌──────────────┐    TCP+JSONL    ┌──────────────┐
//	│ MCP client  │ ─────────────→ │   Bridge     │ ←─────────────→ │ Unity Editor │
//	│ (Claude/etc)│                │   (this)     │                 │              │
//	└─────────────┘                └──────────────┘                 └──────────────┘
//	                                long-lived                       reloads, reconnects
//
// The bridge owns the public MCP HTTP endpoint for one MCP client. It accepts a single Unity
// TCP connection. When Unity disconnects (domain reload), calls already sent to Unity fail at
// once with an error naming the cause (-32003), while not-yet-sent tool-call requests are held
// in a queue and re-dispatched when Unity reconnects.
//
// P1 SCOPE: skeleton only. Just enough to:
//  1. Accept Unity over TCP (with shared-secret token auth)
//  2. Accept Claude Code / curl over HTTP /mcp (Bearer token auth)
//  3. Forward `tools/call` from MCP client → Unity → response
//  4. Survive Unity reload (buffering tool calls, replying to MCP client when Unity is back)
//
// NOT in P1: OAuth discovery, SSE, multi-MCP-client, fault-tolerant reconnect after crash.
// Those land in P2 and beyond.
//
// Build (Windows): go build -o ../../../Editor/Bridge/bin/win-x64/UnityAgentBridge.exe .
package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"log"
	"math"
	"net"
	"net/http"
	"net/url"
	"os"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// ─────────────────────────────────────────────────────────────────────────
// Constants & flags
// ─────────────────────────────────────────────────────────────────────────

const (
	defaultPublicPort                       = 17800 // MCP HTTP endpoint exposed to Claude Code et al.
	defaultInternalPort                     = 17801 // TCP endpoint where Unity connects in.
	mcpEndpointPath                         = "/mcp"
	latestProtocolVersion                   = "2025-06-18"
	defaultProtocolVersionWhenHeaderMissing = "2025-03-26"
	headerProtocolVersion                   = "MCP-Protocol-Version"
	defaultIdleQuitGrace                    = 5 * time.Minute   // Quit after the editor owner and both connections are gone.
	callTimeout                             = 120 * time.Second // Per-call timeout, matches AgentMCPServer.cs default.
	maintenanceInterval                     = 30 * time.Second  // How often the watchdog prunes and checks for idleness.
	ownerCheckInterval                      = time.Second       // Detect Unity exit independently of MCP activity or idle quit.
	ownerExitDrainTimeout                   = 2 * time.Second   // How long MCP handlers get to write their final error before exit.
	defaultHelloTimeout                     = 10 * time.Second  // How long a new connection has to authenticate before it is dropped.
	unityWriteTimeout                       = 5 * time.Second   // Bound dispatch while holding the routing lock.
	defaultDetachAckTimeout                 = 2 * time.Second   // How long a timeout/detach reply waits for Unity's detach_ack.
	maxDetachAfterSeconds                   = 110               // ExecuteUnityTool detachAfterSeconds upper bound (below callTimeout); matches ToolResultRequest.MaxDetachAfterSeconds.
	clientWaitCapSeconds                    = 50                // GetToolCallResult waitSeconds cap (#33); matches ClientWait.MaxSeconds.

	// Auto-spawn passes the editor PID here rather than as --unity-pid: a stale binary built
	// before that flag existed ignores an unknown variable, but exits on an unknown flag.
	unityPIDEnv = "UNITY_AGENT_UNITY_PID"
)

var (
	publicPort    = flag.Int("public-port", defaultPublicPort, "HTTP port for MCP clients")
	internalPort  = flag.Int("internal-port", defaultInternalPort, "TCP port where Unity connects")
	authToken     = flag.String("token", "", "Shared secret for both MCP Bearer auth and Unity hello (REQUIRED)")
	logFile       = flag.String("log", "", "Optional log file path. Empty = stderr only.")
	verbose       = flag.Bool("verbose", false, "Verbose logging")
	unityPID      = flag.Int("unity-pid", 0, "Owning Unity editor process ID. Exit when this process exits; also learned from an authenticated hello. Defaults to $"+unityPIDEnv+".")
	idleQuitGrace = flag.Duration("idle-quit", defaultIdleQuitGrace,
		"Exit after this long with no living Unity owner, Unity connection, or MCP client activity (e.g. 5m, 30s). Zero or negative disables the idle quit entirely.")
)

// ─────────────────────────────────────────────────────────────────────────
// Bridge: shared state between HTTP and TCP halves
// ─────────────────────────────────────────────────────────────────────────

type pendingCall struct {
	ID       string          // bridge-internal request id (uuid-ish string)
	Tool     string          // tool name
	Args     json.RawMessage // tool arguments
	Response chan callResult // receives when Unity responds, disconnects, or times out
	Created  time.Time
	Context  context.Context // MCP request context; nil for internal/test calls
	Lease    *unityLease     // nil for a call admitted without a reservation
	// The Unity connection this call was written to, nil while it sits in queueWhenDown.
	// Lets the connection's cleanup fail exactly the calls that died with it — not the ones
	// still queued, and not ones already re-dispatched on a newer connection. Guarded by
	// Bridge.mu.
	DispatchedOn  net.Conn
	DispatchedPID int          // authenticated Unity PID captured at the actual write
	FollowOf      *pendingCall // original call, only for Bridge-generated receipt lookups
}

type callResult struct {
	CallID        string // ledger id of a call that reached Unity (#37); set on timeouts and interruptions
	CallState     string // its ledger state as Unity acknowledged it, or "unknown"
	OK            bool
	Text          string
	Error         string
	Reason        string
	Suggestion    string // optional recovery step for this particular failure
	ErrCode       int
	Data          string // JSON-RPC error.data: guidance for the caller, never shown on success
	Failure       *toolFailure
	ImageBase64   string
	ImageMimeType string
	LeaseStatus   *unityLeaseStatus
	FollowPending bool // trusted Editor metadata, independent of result text and paging
}

// Error code for a call that was dispatched to Unity and then orphaned by the connection
// closing underneath it. Distinct from -32001 (Timeout) so a client can tell "Unity went
// away" from "the tool is slow" without waiting callTimeout to find out, and from -32002,
// which the Unity side already uses for "main thread blocked" (AgentMCPBridgeClient /
// AgentMCPServer reject a call up front when a modal dialog holds the main thread).
const errCodeInterrupted = -32003

// errCallCanceled is internal: it tells a reconnect flush that the HTTP caller
// went away before the queued call could be dispatched.
var errCallCanceled = errors.New("call canceled")

// Bridge holds the routing state. There is exactly one of these per process.
type Bridge struct {
	token string

	// How long a freshly accepted connection has to send its hello. A field rather than a
	// constant so tests can shorten it without a package-level global.
	helloTimeout time.Duration

	mu             sync.Mutex
	unityConn      net.Conn // current Unity TCP connection (nil if disconnected)
	unityWriter    *bufio.Writer
	pending        map[string]*pendingCall // bridge-id → call
	abandonedCalls map[string]net.Conn     // sent calls whose HTTP request ended before a result
	queueWhenDown  []*pendingCall          // calls received while Unity was disconnected
	mcpClientCount int                     // MCP HTTP requests currently being served (idle-quit guard)
	lastActivity   time.Time               // last Unity message OR MCP HTTP request; drives the idle quit
	ownerUnityPID  int                     // authenticated editor process; survives its TCP disconnect during reload
	exitUnityPID   int                     // last owning editor; still monitored after MCP is disabled
	editorQuitDone chan struct{}           // closed after the current editor's explicit quit has answered dispatched calls
	ownerExited    bool                    // exit committed; new calls and connections are refused while draining
	httpServer     *http.Server            // drained on owner exit so callers get an error, not a reset
	lease          *unityLease

	unityStatus           editorStatus // latest status published by the current connection
	unityStatusAt         time.Time    // when the bridge received that status
	unityDisconnectReason string       // why the last Unity connection closed

	// How long a tools/call waits before answering -32001, and how long a timeout or detach
	// reply waits for Unity's detach_ack. Fields so tests can shorten them.
	callTimeout      time.Duration
	detachAckTimeout time.Duration
	detachWaiters    map[string]chan string // call id → waiter for its detach_ack; guarded by mu

	// Atomic counters for diagnostics
	callsServed atomic.Uint64
}

func newBridge(token string) *Bridge {
	return &Bridge{
		token:          token,
		helloTimeout:   defaultHelloTimeout,
		pending:        make(map[string]*pendingCall),
		abandonedCalls: make(map[string]net.Conn),
		lastActivity:   time.Now(),

		callTimeout:      callTimeout,
		detachAckTimeout: defaultDetachAckTimeout,
		detachWaiters:    make(map[string]chan string),
	}
}

// ─────────────────────────────────────────────────────────────────────────
// Unity-side: TCP server (single connection)
// ─────────────────────────────────────────────────────────────────────────

// Wire format (each direction): one JSON object per line, newline-terminated.
//
// Unity → Bridge (handshake):
//
//	{"type":"hello","version":"1","token":"...","unityPid":1234}
//
// unityPid is optional for compatibility with older editors. When present, the bridge keeps
// its HTTP endpoint alive while that editor process is running, including long reloads,
// and exits when that process exits, regardless of MCP activity or --idle-quit.
//
// Unity → Bridge (response to a call):
//
//	{"type":"result","id":"...","ok":true,"text":"..."}
//	{"type":"error", "id":"...","code":-32000,"message":"...","data":"..."}
//
// Unity → Bridge (reload notice; sent in beforeAssemblyReload):
//
//	{"type":"shutdown","reason":"domain_reload"}
//
// Unity → Bridge (editor quit notice; owner retained until the process exits):
//
//	{"type":"shutdown","reason":"editor_quit"}
//
// Bridge → Unity (call dispatch):
//
//	{"type":"call","id":"...","tool":"WriteFile","args":{...}}
//
// Bridge → Unity (handshake ack):
//
//	{"type":"hello_ack","ok":true,"unityStatus":true}
//	{"type":"hello_ack","ok":false,"error":"bad token"}
//
// Bridge → Unity (the caller stopped waiting for a dispatched call, #37):
//
//	{"type":"detach","id":"...","reason":"timeout|detached|client_gone","abortIfQueued":true}
//
// Unity records it in its call ledger without the main thread and aborts the call only when it
// is still queued and abortIfQueued is set (a running call cannot be interrupted). It answers:
//
//	{"type":"detach_ack","id":"...","state":"running|queued|cancelled_before_start|succeeded|failed|...|unknown"}
//
// An older Unity ignores the detach frame; the bridge then reports the state as "unknown".
type wireMsg struct {
	Type          string          `json:"type"`
	Version       string          `json:"version,omitempty"`
	Token         string          `json:"token,omitempty"`
	UnityPID      int             `json:"unityPid,omitempty"`
	ID            string          `json:"id,omitempty"`
	Tool          string          `json:"tool,omitempty"`
	Args          json.RawMessage `json:"args,omitempty"`
	OK            bool            `json:"ok,omitempty"`
	Text          string          `json:"text,omitempty"`
	Error         string          `json:"error,omitempty"`
	Message       string          `json:"message,omitempty"`
	Code          int             `json:"code,omitempty"`
	Data          string          `json:"data,omitempty"`
	Reason        string          `json:"reason,omitempty"`
	Failure       *toolFailure    `json:"failure,omitempty"`
	FollowPending bool            `json:"followPending,omitempty"`
	ImageBase64   string          `json:"imageBase64,omitempty"`
	ImageMimeType string          `json:"imageMimeType,omitempty"`
	AbortIfQueued bool            `json:"abortIfQueued,omitempty"`
	State         string          `json:"state,omitempty"`

	UnityStatus     bool   `json:"unityStatus,omitempty"`
	Status          string `json:"status,omitempty"`
	MainThreadAgeMS *int   `json:"mainThreadAgeMs,omitempty"`
	PlayMode        string `json:"playMode,omitempty"`
}

func (b *Bridge) startUnityTCPServer(addr string) error {
	ln, err := net.Listen("tcp", addr)
	if err != nil {
		return fmt.Errorf("listen %s: %w", addr, err)
	}
	log.Printf("[bridge] unity TCP listening on %s", addr)

	go func() {
		for {
			conn, err := ln.Accept()
			if err != nil {
				log.Printf("[bridge] accept error: %v", err)
				return
			}
			go b.handleUnityConn(conn)
		}
	}()
	return nil
}

func (b *Bridge) swapUnityConn(newConn net.Conn, unityPID int) bool {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.ownerExited {
		return false
	}
	if lease := b.lease; lease != nil && unityPID > 0 {
		if lease.editorPID > 0 && lease.editorPID != unityPID {
			b.drainLeaseLocked(lease, "A different Unity Editor connected before this call was dispatched.")
		} else {
			lease.editorPID = unityPID
		}
	}
	if b.unityConn != nil && b.unityConn != newConn {
		log.Printf("[bridge] dropping previous Unity connection (new connection arrived)")
		_ = b.unityConn.Close()
	}
	b.unityConn = newConn
	b.unityWriter = bufio.NewWriter(newConn)
	b.unityStatus = editorStatus{}
	b.unityStatusAt = time.Time{}
	b.unityDisconnectReason = ""
	b.editorQuitDone = nil
	// Only an authenticated hello reaches this method. Keep the owner after TCP disconnect:
	// Unity can spend much longer than idleQuitGrace reloading or wait for focus to reconnect.
	// A legacy hello without a PID keeps the original connection-based idle behavior.
	b.ownerUnityPID = unityPID
	b.exitUnityPID = unityPID
	b.lastActivity = time.Now()
	return true
}

// releaseUnityOwner allows the idle fallback when MCP is disabled or switched to InProc.
// Nothing will reconnect. Keep exitUnityPID so Unity exit still stops the bridge if MCP
// traffic prevents the idle fallback from firing first.
// Only the current connection may release: a retired one must not clear its replacement.
func (b *Bridge) releaseUnityOwner(conn net.Conn) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.unityConn == conn {
		b.ownerUnityPID = 0
		if lease := b.lease; lease != nil {
			b.drainLeaseLocked(lease, "The reserved Unity Editor shut down its Bridge connection.")
		}
	}
}

func (b *Bridge) handleUnityConn(conn net.Conn) {
	// Set from the "shutdown" message, if Unity sends one before the socket closes. Local to
	// this connection on purpose: a reason announced on one connection must never be
	// attributed to another.
	shutdownReason := ""

	defer func() {
		_ = conn.Close()
		b.mu.Lock()
		if b.unityConn == conn {
			b.unityConn = nil
			b.unityWriter = nil
			b.unityStatus = editorStatus{}
			b.unityStatusAt = time.Time{}
			b.unityDisconnectReason = shutdownReason
			if shutdownReason == "editor_quit" {
				// Signal only after failInterruptedCalls has delivered the specific quit errors.
				// A replacement hello clears this channel without observing the old quit.
				b.editorQuitDone = make(chan struct{})
				defer close(b.editorQuitDone)
			}
			if b.unityDisconnectReason == "" {
				b.unityDisconnectReason = "transport_closed"
			}
		}
		// Reset lastActivity on disconnect so the idle-quit grace period starts fresh from
		// the moment Unity went away — not from when it first connected. Without this, a
		// long-lived Unity session followed by a domain reload would cause the bridge to
		// quit immediately because lastActivity was set when Unity originally connected
		// (potentially many minutes ago) and the watchdog sees `now - lastActivity > grace`.
		b.lastActivity = time.Now()
		b.mu.Unlock()
		log.Printf("[bridge] unity connection closed")

		// Calls already written to this connection can never be answered: the Unity that
		// received them is gone (domain reload wipes its pending table; a crash wipes
		// everything). Left alone they sit in `pending` until the HTTP handler's
		// callTimeout fires, so the caller waits the full 120 s to learn nothing. Fail
		// them now, and say why, so the caller can move straight to the post-reload
		// checks. They are NOT re-sent: the typical victim is the call that caused the
		// reload (RefreshAssetDatabase), which would then run twice.
		b.failInterruptedCalls(conn, shutdownReason)
	}()

	scanner := bufio.NewScanner(conn)
	scanner.Buffer(make([]byte, 0, 64*1024), 16*1024*1024) // 16MB max line for big tool results
	authed := false

	// Until the hello lands, nothing ties this connection to a live editor and nothing else
	// will ever close it: swapUnityConn — which drops the connection it replaces — now runs
	// only after the hello has been acknowledged. Without a deadline here, a local process
	// that opens a socket and stays silent parks this goroutine and its file descriptor for
	// the life of the bridge. Cleared once authenticated: an editor may legitimately sit
	// idle for hours between calls.
	if err := conn.SetReadDeadline(time.Now().Add(b.helloTimeout)); err != nil {
		log.Printf("[bridge] failed to set hello deadline: %v", err)
		return
	}

	for scanner.Scan() {
		line := scanner.Bytes()
		if len(line) == 0 {
			continue
		}
		// Each successful message keeps lastActivity recent, so a long-lived connection
		// also "earns" a fresh grace period at the moment it eventually disconnects.
		b.mu.Lock()
		b.lastActivity = time.Now()
		b.mu.Unlock()
		var msg wireMsg
		if err := json.Unmarshal(line, &msg); err != nil {
			log.Printf("[bridge] unity sent malformed JSON: %v", err)
			continue
		}

		if !authed {
			if msg.Type != "hello" {
				_ = b.writeUnityMsg(conn, wireMsg{Type: "hello_ack", OK: false, Error: "expected hello first"})
				return
			}
			if msg.Token != b.token {
				_ = b.writeUnityMsg(conn, wireMsg{Type: "hello_ack", OK: false, Error: "bad token"})
				log.Printf("[bridge] unity auth failed (token mismatch)")
				return
			}
			// Do not replace the current Unity connection until this connection has
			// authenticated and its acknowledgement is on the wire. Otherwise any
			// local process can connect with a bad token, evict a healthy editor
			// session, or race a call write with the handshake acknowledgement.
			if err := b.writeUnityMsg(conn, wireMsg{Type: "hello_ack", OK: true, UnityStatus: true}); err != nil {
				log.Printf("[bridge] failed to acknowledge Unity hello: %v", err)
				return
			}
			if err := conn.SetReadDeadline(time.Time{}); err != nil {
				log.Printf("[bridge] failed to clear hello deadline: %v", err)
				return
			}
			if !b.swapUnityConn(conn, msg.UnityPID) {
				return
			}
			authed = true
			log.Printf("[bridge] unity authed (version=%s ownerPid=%d)", msg.Version, msg.UnityPID)
			b.flushQueuedCalls()
			continue
		}

		switch msg.Type {
		case "unity_status":
			b.noteUnityStatus(conn, editorStatus{
				Status: msg.Status, MainThreadAgeMS: msg.MainThreadAgeMS, PlayMode: msg.PlayMode, Reason: msg.Reason,
			})
		case "result":
			b.deliverResult(conn, msg.ID, callResult{
				OK: true, Text: msg.Text, Failure: msg.Failure, FollowPending: msg.FollowPending,
				ImageBase64: msg.ImageBase64, ImageMimeType: msg.ImageMimeType,
			})
		case "error":
			b.deliverResult(conn, msg.ID, callResult{OK: false, Error: msg.Message, Reason: msg.Reason, ErrCode: msg.Code, Data: msg.Data, Failure: msg.Failure})
		case "detach_ack":
			b.deliverDetachAck(conn, msg.ID, msg.State)
		case "shutdown":
			log.Printf("[bridge] unity announced shutdown (reason=%s)", msg.Reason)
			// Connection will close shortly — the deferred cleanup fails the in-flight
			// calls and uses this reason to tell a planned reload from a lost connection.
			shutdownReason = msg.Reason
			if msg.Reason == "editor_quit" {
				return
			}
			if msg.Reason != "domain_reload" {
				b.releaseUnityOwner(conn)
			}
		default:
			log.Printf("[bridge] unknown message type from unity: %s", msg.Type)
		}
	}

	if err := scanner.Err(); err != nil && !errors.Is(err, io.EOF) {
		log.Printf("[bridge] unity scanner error: %v", err)
	}
}

func (b *Bridge) writeUnityMsg(conn net.Conn, msg wireMsg) error {
	bytes, err := json.Marshal(msg)
	if err != nil {
		return err
	}
	bytes = append(bytes, '\n')
	_, err = conn.Write(bytes)
	return err
}

// pruneStaleQueuedCalls drops queued calls older than callTimeout and returns how many went.
//
// The HTTP handler gives up on a call after callTimeout, but a call that remains in
// `queueWhenDown` would still be dispatched to Unity on reconnect and actually run, which is
// dangerous for destructive tools. Pruning also wakes a handler that lost the timeout race.
func (b *Bridge) pruneStaleQueuedCalls(now time.Time) int {
	b.mu.Lock()
	defer b.mu.Unlock()

	kept := b.queueWhenDown[:0]
	dropped := 0
	for _, call := range b.queueWhenDown {
		if age := now.Sub(call.Created); age > b.callTimeout {
			delete(b.pending, call.ID)
			const state = "cancelled_before_start"
			select {
			case call.Response <- callResult{OK: false, Error: "Timeout", ErrCode: -32001, CallID: call.ID, CallState: state,
				Data: fmt.Sprintf("Tool '%s' was queued for longer than %s while Unity was disconnected.\ncallId: %s\nstate: %s (%s)",
					call.Tool, formatCallLimit(b.callTimeout), call.ID, state, explainCallState(state))}:
			default:
			}
			log.Printf("[bridge] dropping stale queued call id=%s tool=%s age=%s (over %s, caller already gave up)",
				call.ID, call.Tool, age.Round(time.Second), b.callTimeout)
			dropped++
			continue
		}
		kept = append(kept, call)
	}
	b.queueWhenDown = kept
	return dropped
}

// flushQueuedCalls re-dispatches calls that arrived while Unity was disconnected.
// Calls that outlived callTimeout are discarded first — see pruneStaleQueuedCalls.
func (b *Bridge) flushQueuedCalls() {
	if dropped := b.pruneStaleQueuedCalls(time.Now()); dropped > 0 {
		log.Printf("[bridge] discarded %d stale queued call(s) on reconnect", dropped)
	}

	b.mu.Lock()
	queue := b.queueWhenDown
	b.queueWhenDown = nil
	b.mu.Unlock()

	for _, call := range queue {
		log.Printf("[bridge] flushing queued call id=%s tool=%s", call.ID, call.Tool)
		if err := b.dispatchToUnity(call); err != nil {
			if errors.Is(err, errCallCanceled) {
				log.Printf("[bridge] skipping canceled queued call id=%s tool=%s", call.ID, call.Tool)
				continue
			}
			if b.cancelPendingCall(call) {
				call.Response <- callResult{OK: false, Error: "dispatch after reconnect failed: " + err.Error(), ErrCode: -32603}
			}
		}
	}
}

// dispatchToUnity sends a call message to Unity. Caller must have already inserted into pending map.
// If Unity is not connected, the call is queued and returns nil (deferred dispatch).
func (b *Bridge) dispatchToUnity(call *pendingCall) error {
	b.mu.Lock()
	defer b.mu.Unlock()
	b.expireLeaseLocked(time.Now())
	if call.Context != nil {
		select {
		case <-call.Context.Done():
			return errCallCanceled
		default:
		}
	}
	if current, ok := b.pending[call.ID]; !ok || current != call {
		return errCallCanceled
	}

	if b.unityConn == nil {
		log.Printf("[bridge] queueing call id=%s (unity not connected)", call.ID)
		b.queueWhenDown = append(b.queueWhenDown, call)
		return nil
	}
	// Check under the same lock as the write, including when flushing a reconnect queue.
	if origin := call.FollowOf; origin != nil && origin.DispatchedOn != b.unityConn &&
		(origin.DispatchedPID <= 0 || origin.DispatchedPID != b.ownerUnityPID) {
		return errFollowEditorChanged
	}
	// Mark before writing: if the write itself fails the caller drops the call from pending
	// anyway, and marking late would leave a window where the connection dies between the
	// write and the mark and the call is never failed.
	call.DispatchedOn = b.unityConn
	call.DispatchedPID = b.ownerUnityPID
	return b.writeUnityFrameLocked(wireMsg{Type: "call", ID: call.ID, Tool: call.Tool, Args: call.Args})
}

// writeUnityFrameLocked writes one frame to the current Unity connection under b.mu, bounded by
// unityWriteTimeout. A failed write closes the connection (its cleanup fails what it carried).
func (b *Bridge) writeUnityFrameLocked(msg wireMsg) error {
	conn := b.unityConn
	if conn == nil || b.unityWriter == nil {
		return errors.New("unity not connected")
	}
	bytes, err := json.Marshal(msg)
	if err != nil {
		return err
	}
	bytes = append(bytes, '\n')
	if err := conn.SetWriteDeadline(time.Now().Add(unityWriteTimeout)); err != nil {
		_ = conn.Close()
		return err
	}
	defer conn.SetWriteDeadline(time.Time{})
	if _, err := b.unityWriter.Write(bytes); err != nil {
		_ = conn.Close()
		return err
	}
	if err := b.unityWriter.Flush(); err != nil {
		_ = conn.Close()
		return err
	}
	return nil
}

// detachFromUnity tells Unity that the caller stopped waiting for call (#37) and returns the
// call's ledger state from Unity's detach_ack, waiting up to detachAckTimeout. It never holds
// b.mu while waiting. With abortIfQueued, Unity drops the call if it has not started yet; a
// running call keeps running and its result stays readable with GetToolCallResult.
//
// The caller must already have removed call from pending (cancelPendingCall). A call that was
// still in queueWhenDown was dropped by that and never reaches Unity: "cancelled_before_start".
// With wait=false the frame is fire-and-forget and the result is "".
func (b *Bridge) detachFromUnity(call *pendingCall, reason string, abortIfQueued bool, wait bool) string {
	b.mu.Lock()
	if call.DispatchedOn == nil {
		b.mu.Unlock()
		return "cancelled_before_start"
	}
	if b.unityConn == nil || b.unityConn != call.DispatchedOn {
		b.mu.Unlock()
		return "unknown"
	}
	var ack chan string
	if wait {
		ack = make(chan string, 1)
		b.detachWaiters[call.ID] = ack
	}
	err := b.writeUnityFrameLocked(wireMsg{Type: "detach", ID: call.ID, Reason: reason, AbortIfQueued: abortIfQueued})
	if err != nil && wait {
		delete(b.detachWaiters, call.ID)
	}
	b.mu.Unlock()
	if err != nil {
		log.Printf("[bridge] detach id=%s reason=%s not sent: %v", call.ID, reason, err)
		return "unknown"
	}
	if !wait {
		return ""
	}
	timer := time.NewTimer(b.detachAckTimeout)
	defer timer.Stop()
	select {
	case state := <-ack:
		return state
	case <-timer.C:
		b.mu.Lock()
		if b.detachWaiters[call.ID] == ack {
			delete(b.detachWaiters, call.ID)
		}
		b.mu.Unlock()
		select {
		case state := <-ack: // acked just as the timer fired
			return state
		default:
		}
		log.Printf("[bridge] no detach_ack for id=%s within %s (older Unity?)", call.ID, b.detachAckTimeout)
		return "unknown"
	}
}

// deliverDetachAck hands Unity's acknowledged state to the waiting detachFromUnity. A call
// Unity cancelled before it started will never send a result, so its reservation fence in
// abandonedCalls is released here instead of waiting for the connection to close.
func (b *Bridge) deliverDetachAck(conn net.Conn, id, state string) {
	if state == "" {
		state = "unknown"
	}
	b.mu.Lock()
	defer b.mu.Unlock()
	if ack, ok := b.detachWaiters[id]; ok {
		delete(b.detachWaiters, id)
		select {
		case ack <- state:
		default:
		}
	}
	if state == "cancelled_before_start" {
		if previous, abandoned := b.abandonedCalls[id]; abandoned && previous == conn {
			delete(b.abandonedCalls, id)
			b.finishLeaseDrainLocked()
		}
	}
}

// cancelPendingCall removes a call from the pending map and, when it has not
// been sent yet, from the reconnect queue. A call already written to Unity
// cannot be withdrawn from the wire. Keep its ID as a reservation fence until
// that connection answers or goes away.
func (b *Bridge) cancelPendingCall(call *pendingCall) bool {
	b.mu.Lock()
	defer b.mu.Unlock()

	current, ok := b.pending[call.ID]
	if !ok || current != call {
		return false
	}
	delete(b.pending, call.ID)
	if call.DispatchedOn != nil {
		b.abandonedCalls[call.ID] = call.DispatchedOn
		return true
	}
	for i, queued := range b.queueWhenDown {
		if queued != call {
			continue
		}
		copy(b.queueWhenDown[i:], b.queueWhenDown[i+1:])
		b.queueWhenDown[len(b.queueWhenDown)-1] = nil
		b.queueWhenDown = b.queueWhenDown[:len(b.queueWhenDown)-1]
		break
	}
	b.finishLeaseDrainLocked()
	return true
}

// failInterruptedCalls answers every call that was dispatched on `conn` and is still
// unanswered, with an error that names the cause. reason is the "shutdown" reason Unity
// announced, or "" if the socket closed without one.
func (b *Bridge) failInterruptedCalls(conn net.Conn, reason string) {
	b.mu.Lock()
	var interrupted []*pendingCall
	for id, call := range b.pending {
		if call.DispatchedOn == conn {
			interrupted = append(interrupted, call)
			delete(b.pending, id)
		}
	}
	for id, connection := range b.abandonedCalls {
		if connection == conn {
			delete(b.abandonedCalls, id)
		}
	}
	b.finishLeaseDrainLocked()
	b.mu.Unlock()
	if len(interrupted) == 0 {
		return
	}

	now := time.Now()
	for _, call := range interrupted {
		age := now.Sub(call.Created).Round(100 * time.Millisecond)
		target := effectiveToolName(call.Tool, call.Args)
		res := callResult{ErrCode: errCodeInterrupted}
		switch reason {
		case "editor_quit":
			res.Error = "Unity editor quit while this call was running"
			res.Data = fmt.Sprintf("Tool '%s' was interrupted after %s because the Unity editor is "+
				"quitting. The call was NOT re-sent, and it may or may not have taken effect. "+
				"The bridge is closing.", target, age)
			res.Suggestion = "Restart Unity and check whether the operation completed before retrying."
		case "domain_reload":
			res.Error = "Unity reloaded the app domain while this call was running"
			res.Data = fmt.Sprintf("Tool '%s' was interrupted by a domain reload after %s. The call was NOT re-sent.", target, age)
			if strings.EqualFold(target, "RefreshAssetDatabase") {
				res.Data += " Check CompareAssemblyBaseline and GetConsoleLogs after reconnecting."
			}
		default:
			res.Error = "Unity connection lost while this call was running"
			res.Data = fmt.Sprintf("Tool '%s' was interrupted after %s. Unity did not confirm a domain reload. "+
				"The call was NOT re-sent.%s", target, age, reasonSuffix(reason))
		}
		if reason != "editor_quit" {
			// The shutdown frame can be lost during a reload. Some clients show only error.message.
			res.CallID, res.CallState = call.ID, "unknown"
			res.Suggestion = interruptedCallHint(target, call.ID)
			if res.Suggestion != "" {
				res.Error += ". " + res.Suggestion
			}
			if !answeredOffMainThread(target) {
				res.Data += fmt.Sprintf(" callId: %s. After Unity reconnects, read its state with "+
					"ExecuteUnityTool(name:'GetToolCallResult', arguments:{callId:'%s'}) before re-running it.", call.ID, call.ID)
			}
		}
		log.Printf("[bridge] failing interrupted call id=%s tool=%s age=%s reason=%q",
			call.ID, call.Tool, age, reason)
		select {
		case call.Response <- res:
		default:
			// HTTP handler already gave up (timeout) — nobody is listening.
		}
	}
}

// reasonSuffix renders an unexpected shutdown reason for the error data, or nothing.
func reasonSuffix(reason string) string {
	if reason == "" {
		return ""
	}
	return fmt.Sprintf(" (Unity announced shutdown with reason=%q.)", reason)
}

func (b *Bridge) deliverResult(conn net.Conn, id string, result callResult) {
	b.mu.Lock()
	if previous, abandoned := b.abandonedCalls[id]; abandoned && previous == conn {
		delete(b.abandonedCalls, id)
		b.finishLeaseDrainLocked()
		b.mu.Unlock()
		return
	}
	call, ok := b.pending[id]
	ok = ok && call.DispatchedOn == conn
	if ok {
		delete(b.pending, id)
		b.finishLeaseDrainLocked()
	}
	b.mu.Unlock()
	if !ok {
		log.Printf("[bridge] orphan result for unknown id=%s", id)
		return
	}
	select {
	case call.Response <- result:
	default:
		// Response channel full (timeout already happened). Drop.
	}
	b.callsServed.Add(1)
}

// ─────────────────────────────────────────────────────────────────────────
// MCP-side: HTTP server (JSON-RPC over /mcp)
// ─────────────────────────────────────────────────────────────────────────

type rpcRequest struct {
	JsonRPC string          `json:"jsonrpc"`
	ID      json.RawMessage `json:"id,omitempty"`
	Method  string          `json:"method"`
	Params  json.RawMessage `json:"params,omitempty"`
	Result  json.RawMessage `json:"result,omitempty"`
	Error   *rpcError       `json:"error,omitempty"`
}

type rpcResponse struct {
	JsonRPC string          `json:"jsonrpc"`
	ID      json.RawMessage `json:"id,omitempty"`
	Result  any             `json:"result,omitempty"`
	Error   *rpcError       `json:"error,omitempty"`
}

type rpcError struct {
	Code    int    `json:"code"`
	Message string `json:"message"`
	Data    any    `json:"data,omitempty"`
}

// beginMCPRequest / endMCPRequest bracket one authenticated MCP HTTP request.
//
// They keep both idle-quit inputs honest: lastActivity marks the traffic itself (Unity messages
// alone used to be the only thing that counted, so a busy MCP client could not stop the bridge
// from quitting while Unity was down), and mcpClientCount keeps a call that runs longer than the
// grace period from being cut off mid-flight.
func (b *Bridge) beginMCPRequest() {
	b.mu.Lock()
	b.mcpClientCount++
	b.lastActivity = time.Now()
	b.mu.Unlock()
}

func (b *Bridge) endMCPRequest() {
	b.mu.Lock()
	if b.mcpClientCount > 0 {
		b.mcpClientCount--
	}
	b.lastActivity = time.Now()
	b.mu.Unlock()
}

// ownerExitResult is the answer for a call still unanswered when the owning editor exits.
// A queued call never reached Unity; a dispatched one may have partly run.
func ownerExitResult(call *pendingCall) callResult {
	if call.DispatchedOn == nil {
		return callResult{
			OK:      false,
			ErrCode: errCodeInterrupted,
			Error:   "Unity exited before this call could run",
			Data: fmt.Sprintf("Tool '%s' was waiting for Unity to reconnect, but the Unity editor "+
				"process exited. The call was NOT run. Start Unity again before retrying.", call.Tool),
		}
	}
	return callResult{
		OK:      false,
		ErrCode: errCodeInterrupted,
		Error:   "Unity exited while this call was running",
		Data: fmt.Sprintf("Tool '%s' was interrupted because the Unity editor process exited. "+
			"The call was NOT re-sent, and it may or may not have taken effect.", call.Tool),
	}
}

// failCallsForOwnerExit answers every unanswered call, queued or dispatched, and refuses
// calls that arrive afterwards. Returns how many calls it answered.
func (b *Bridge) failCallsForOwnerExit() int {
	b.mu.Lock()
	b.ownerExited = true
	calls := make([]*pendingCall, 0, len(b.pending))
	for _, call := range b.pending {
		calls = append(calls, call)
	}
	b.pending = make(map[string]*pendingCall)
	b.queueWhenDown = nil
	b.mu.Unlock()

	for _, call := range calls {
		select {
		case call.Response <- ownerExitResult(call):
		default:
		}
	}
	return len(calls)
}

// drainAfterOwnerExit lets MCP callers receive a JSON-RPC error instead of a connection
// reset. Shutdown stops accepting connections and waits, up to timeout, for handlers to
// write the answers that failCallsForOwnerExit just delivered.
func (b *Bridge) drainAfterOwnerExit(timeout time.Duration) {
	if failed := b.failCallsForOwnerExit(); failed > 0 {
		log.Printf("[bridge] answered %d unfinished call(s) after Unity exited", failed)
	}
	b.mu.Lock()
	srv := b.httpServer
	b.mu.Unlock()
	if srv == nil {
		return
	}
	ctx, cancel := context.WithTimeout(context.Background(), timeout)
	defer cancel()
	if err := srv.Shutdown(ctx); err != nil {
		log.Printf("[bridge] MCP responses not fully drained before exit: %v", err)
	}
}

// Commit to shutdown after an explicit editor quit or process exit. Unity can wait
// for its child process during cleanup, so an explicit quit must not wait for PID death.
// A TCP disconnect alone may be a reload.
func (b *Bridge) shouldQuitWhenOwnerExited(isAlive func(int) bool) bool {
	b.mu.Lock()
	ownerPID, quitDone := b.exitUnityPID, b.editorQuitDone
	b.mu.Unlock()
	if quitDone != nil {
		select {
		case <-quitDone:
		default:
			return false
		}
	} else if ownerPID <= 0 || isAlive(ownerPID) {
		return false
	}
	// Revalidate before draining, including a replacement with the same PID.
	b.mu.Lock()
	defer b.mu.Unlock()
	if b.exitUnityPID != ownerPID || b.editorQuitDone != quitDone {
		return false
	}
	b.ownerExited = true
	return true
}

// shouldQuitWhenIdle preserves the HTTP endpoint while its owning editor is still running,
// even if that editor has no TCP connection during a long domain reload. Older editors that
// omit unityPid retain the original idle timeout. Process checks run outside the bridge lock.
func (b *Bridge) shouldQuitWhenIdle(now time.Time, grace time.Duration, isAlive func(int) bool) bool {
	if grace <= 0 {
		return false
	}
	b.mu.Lock()
	b.expireLeaseLocked(now)
	idle := b.unityConn == nil && b.lease == nil && b.mcpClientCount == 0 && now.Sub(b.lastActivity) > grace
	ownerPID := b.ownerUnityPID
	b.mu.Unlock()
	if !idle || (ownerPID > 0 && isAlive(ownerPID)) {
		return false
	}
	// A new hello or MCP request may arrive during the OS query. Recheck the same owner
	// and idle state before deciding to exit rather than relying on the earlier snapshot.
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.ownerUnityPID == ownerPID && b.unityConn == nil && b.lease == nil && b.mcpClientCount == 0 && now.Sub(b.lastActivity) > grace
}

func (b *Bridge) startMCPHTTPServer(addr string) error {
	mux := http.NewServeMux()
	mux.HandleFunc("/", b.handleRoot)
	mux.HandleFunc(mcpEndpointPath, b.handleMCP)

	srv := &http.Server{
		Addr:              addr,
		Handler:           mux,
		ReadHeaderTimeout: 30 * time.Second,
	}
	b.mu.Lock()
	b.httpServer = srv
	b.mu.Unlock()
	go func() {
		log.Printf("[bridge] mcp HTTP listening on %s%s", addr, mcpEndpointPath)
		if err := srv.ListenAndServe(); err != nil && !errors.Is(err, http.ErrServerClosed) {
			log.Fatalf("[bridge] http server error: %v", err)
		}
	}()
	return nil
}

func (b *Bridge) handleRoot(w http.ResponseWriter, r *http.Request) {
	if rejectDisallowedOrigin(w, r) {
		return
	}
	if r.URL.Path != "/" && r.URL.Path != "/health" {
		http.NotFound(w, r)
		return
	}
	w.Header().Set("Content-Type", "application/json")
	fmt.Fprintf(w, `{"server":"UnityAgentBridge","status":"ok","calls_served":%d}`, b.callsServed.Load())
}

func (b *Bridge) handleMCP(w http.ResponseWriter, r *http.Request) {
	if rejectDisallowedOrigin(w, r) {
		return
	}

	// CORS for local tools
	applyCORSHeaders(w, r.Header.Get("Origin"))
	w.Header().Set("Access-Control-Allow-Methods", "GET, POST, DELETE, OPTIONS")
	w.Header().Set("Access-Control-Allow-Headers", "Content-Type, Authorization, MCP-Protocol-Version, Mcp-Session-Id, Last-Event-ID, "+unityLeaseHeader)
	w.Header().Set("Access-Control-Expose-Headers", "MCP-Protocol-Version, Mcp-Session-Id")

	if r.Method == http.MethodOptions {
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if !validProtocolVersionHeader(r.Header.Get(headerProtocolVersion)) {
		http.Error(w, "unsupported MCP protocol version", http.StatusBadRequest)
		return
	}
	w.Header().Set(headerProtocolVersion, effectiveProtocolVersionForHeader(r.Header.Get(headerProtocolVersion)))
	if r.Method == http.MethodGet {
		// Bridge P1 does not provide a standalone server-to-client SSE channel.
		// Streamable HTTP allows servers to signal that by returning 405.
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if r.Method == http.MethodDelete {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if r.Method != http.MethodPost {
		http.Error(w, "method not allowed", http.StatusMethodNotAllowed)
		return
	}
	if warnPostAcceptHeader(r.Header.Get("Accept")) {
		log.Printf("[bridge] non-compliant POST Accept header; continuing for compatibility: %q", r.Header.Get("Accept"))
	}

	// Bearer auth — must match shared token.
	if !b.checkBearer(r.Header.Get("Authorization")) {
		// Per AgentMCPServer.cs convention: respond 200 with JSON-RPC error so Claude Code
		// does not try OAuth discovery. P1 uses static Bearer only.
		writeJSONRPCError(w, json.RawMessage("null"), -32001, "Unauthorized", "Missing or invalid Authorization header.")
		return
	}

	// From here on the caller is a legitimate MCP client, so its traffic counts as activity and
	// postpones the idle quit. Unauthenticated noise deliberately does not.
	b.beginMCPRequest()
	defer b.endMCPRequest()

	body, err := io.ReadAll(io.LimitReader(r.Body, 2*1024*1024))
	if err != nil {
		writeJSONRPCError(w, json.RawMessage("null"), -32700, "Parse error", err.Error())
		return
	}
	var req rpcRequest
	if err := json.Unmarshal(body, &req); err != nil {
		writeJSONRPCError(w, json.RawMessage("null"), -32700, "Parse error", err.Error())
		return
	}
	if req.JsonRPC != "2.0" {
		writeJSONRPCError(w, json.RawMessage("null"), -32600, "Invalid Request", "jsonrpc must be \"2.0\".")
		return
	}
	if !validJSONRPCID(req.ID) {
		writeJSONRPCError(w, json.RawMessage("null"), -32600, "Invalid Request", "id must be a string, number, or null.")
		return
	}
	if req.Method != "" && (len(req.Result) > 0 || req.Error != nil) {
		writeJSONRPCError(w, json.RawMessage("null"), -32600, "Invalid Request", "request must not include result or error.")
		return
	}

	if *verbose {
		log.Printf("[bridge] mcp ← %s id=%s", req.Method, string(req.ID))
	}

	if req.Method == "" {
		isResponse, validResponse := classifyJSONRPCResponse(req)
		if isResponse && validResponse {
			w.WriteHeader(http.StatusAccepted)
			return
		}
		if isResponse {
			writeJSONRPCError(w, json.RawMessage("null"), -32600, "Invalid Request", "JSON-RPC response must include exactly one of result or error.")
			return
		}
	}
	if req.Method == "" {
		writeJSONRPCError(w, json.RawMessage("null"), -32600, "Invalid Request", "Missing method.")
		return
	}

	// Notifications (no response expected).
	if len(req.ID) == 0 || string(req.ID) == "null" {
		w.WriteHeader(http.StatusAccepted)
		return
	}

	switch req.Method {
	case "initialize":
		protocolVersion := negotiateProtocolVersionFromParams(req.Params)
		w.Header().Set(headerProtocolVersion, protocolVersion)
		writeJSONRPCResult(w, req.ID, b.handleInitialize(protocolVersion))
	case "ping":
		writeJSONRPCResult(w, req.ID, map[string]any{})
	case "tools/list":
		writeJSONRPCResult(w, req.ID, b.handleToolsList())
	case "prompts/list":
		writeJSONRPCResult(w, req.ID, map[string]any{"prompts": []any{}})
	case "resources/list":
		writeJSONRPCResult(w, req.ID, map[string]any{"resources": []any{}})
	case "resources/templates/list":
		writeJSONRPCResult(w, req.ID, map[string]any{"resourceTemplates": []any{}})
	case "tools/call":
		b.handleToolsCallContext(w, req, r.Context(), r.Header.Get(unityLeaseHeader))
	default:
		writeJSONRPCError(w, req.ID, -32601, "Method not found", req.Method)
	}
}

func effectiveProtocolVersionForHeader(header string) string {
	header = strings.TrimSpace(header)
	if header == "" {
		return defaultProtocolVersionWhenHeaderMissing
	}
	return header
}

func negotiateProtocolVersion(requested string) string {
	if supportedProtocolVersion(requested) {
		return requested
	}
	return latestProtocolVersion
}

func negotiateProtocolVersionFromParams(rawParams json.RawMessage) string {
	if len(rawParams) == 0 {
		return latestProtocolVersion
	}
	var params struct {
		ProtocolVersion string `json:"protocolVersion"`
	}
	if err := json.Unmarshal(rawParams, &params); err != nil {
		return latestProtocolVersion
	}
	return negotiateProtocolVersion(params.ProtocolVersion)
}

func classifyJSONRPCResponse(req rpcRequest) (isResponse bool, valid bool) {
	hasResult := len(req.Result) > 0
	hasError := req.Error != nil
	if !hasResult && !hasError {
		return false, false
	}
	return true, len(req.ID) > 0 && hasResult != hasError
}

func supportedProtocolVersion(version string) bool {
	switch strings.TrimSpace(version) {
	case latestProtocolVersion, defaultProtocolVersionWhenHeaderMissing, "2024-11-05":
		return true
	default:
		return false
	}
}

func validProtocolVersionHeader(header string) bool {
	header = strings.TrimSpace(header)
	return header == "" || supportedProtocolVersion(header)
}

func acceptsJSONAndEventStream(header string) bool {
	return headerContainsMediaType(header, "application/json") &&
		headerContainsMediaType(header, "text/event-stream")
}

func warnPostAcceptHeader(header string) bool {
	return strings.TrimSpace(header) != "" && !acceptsJSONAndEventStream(header)
}

func rejectDisallowedOrigin(w http.ResponseWriter, r *http.Request) bool {
	if validOriginHeader(r.Header.Get("Origin")) {
		return false
	}
	http.Error(w, "forbidden origin", http.StatusForbidden)
	return true
}

func applyCORSHeaders(w http.ResponseWriter, originHeader string) {
	origin := strings.TrimSpace(originHeader)
	if origin == "" {
		origin = "*"
	} else {
		w.Header().Add("Vary", "Origin")
	}
	w.Header().Set("Access-Control-Allow-Origin", origin)
}

func validOriginHeader(header string) bool {
	origin := strings.TrimSpace(header)
	if origin == "" {
		return true
	}
	if strings.EqualFold(origin, "null") {
		return false
	}
	u, err := url.Parse(origin)
	if err != nil || u.Scheme == "" || u.Host == "" {
		return false
	}
	if u.User != nil || (u.Path != "" && u.Path != "/") || u.RawQuery != "" || u.Fragment != "" {
		return false
	}
	if !strings.EqualFold(u.Scheme, "http") && !strings.EqualFold(u.Scheme, "https") {
		return false
	}
	host := strings.ToLower(u.Hostname())
	if host == "localhost" {
		return true
	}
	ip := net.ParseIP(host)
	return ip != nil && ip.IsLoopback()
}

func headerContainsMediaType(header, mediaType string) bool {
	for _, part := range strings.Split(header, ",") {
		item := strings.TrimSpace(part)
		if idx := strings.IndexByte(item, ';'); idx >= 0 {
			item = strings.TrimSpace(item[:idx])
		}
		if strings.EqualFold(item, mediaType) {
			return true
		}
	}
	return false
}

func (b *Bridge) checkBearer(header string) bool {
	const prefix = "Bearer "
	if len(header) < len(prefix) || header[:len(prefix)] != prefix {
		return false
	}
	return constantTimeEq(header[len(prefix):], b.token)
}

func constantTimeEq(a, b string) bool {
	if len(a) != len(b) {
		return false
	}
	var diff byte
	for i := 0; i < len(a); i++ {
		diff |= a[i] ^ b[i]
	}
	return diff == 0
}

// handleInitialize returns the same shape as AgentMCPServer.Handlers.HandleInitialize so existing
// MCP clients (Claude Code) treat the bridge as a drop-in replacement.
func (b *Bridge) handleInitialize(protocolVersion string) map[string]any {
	return map[string]any{
		"protocolVersion": protocolVersion,
		"capabilities": map[string]any{
			"experimental": map[string]any{},
			"prompts":      map[string]any{"listChanged": false},
			"resources":    map[string]any{"subscribe": false, "listChanged": false},
			"tools":        map[string]any{"listChanged": true},
		},
		"serverInfo": map[string]any{
			"name":    "UnityAgentBridge",
			"version": "0.1.0",
		},
	}
}

// handleToolsList advertises the InProc tools and the Bridge's local readiness probe.
//
// Editor tool schemas are mirrored from Handlers.HandleToolsList on the C# side. Keep the two
// lists in sync so MCP clients can discover the tools; Unity calls can also be forwarded by name.
func (b *Bridge) handleToolsList() map[string]any {
	return map[string]any{
		"tools": append([]any{
			map[string]any{
				"name":        "SearchUnityTool",
				"description": "Search Unity tools by keyword or space-separated names. Use format='json' for risk and inputSchema (required, types and defaults) of several tools at once. Continue with offset=page.nextOffset.",
				"inputSchema": map[string]any{
					"type": "object",
					"properties": map[string]any{
						"query":  map[string]any{"type": "string"},
						"limit":  map[string]any{"type": "integer", "default": 20, "minimum": 1, "maximum": 200},
						"offset": map[string]any{"type": "integer", "default": 0, "minimum": 0},
						"format": map[string]any{"type": "string", "enum": []any{"text", "json"}, "default": "text"},
					},
					"required": []any{"query"},
				},
			},
			map[string]any{
				"name":        "ExecuteUnityBatch",
				"description": "Run 1-8 approved read-only queries in order. Each result has ok and text, snapshot or error. Check each item. Use ReadUnityToolResultPage for long results.",
				"inputSchema": map[string]any{
					"type": "object", "additionalProperties": false,
					"required": []any{"calls"},
					"properties": map[string]any{
						"leaseToken": map[string]any{"type": "string", "description": "Optional Unity lease for the whole batch."},
						"calls": map[string]any{
							"type": "array", "minItems": 1, "maxItems": 8,
							"items": map[string]any{
								"type": "object", "additionalProperties": false,
								"required": []any{"name"},
								"properties": map[string]any{
									"name": map[string]any{"type": "string", "enum": []any{
										"GetEditorState", "GetPlayModeState", "GetSceneInfo", "ListLoadedScenes",
										"GetConsoleLogs", "ListRootObjects", "ListChildren", "GetHierarchyTree",
										"FindObjectsByName", "FindObjectsByComponent", "GetTransformPath", "GetTransform",
										"InspectGameObject", "GetComponentProperties", "GetProperty",
									}},
									"arguments": map[string]any{"type": "object"},
								},
							},
						},
					},
				},
			},
			map[string]any{
				"name":        "DescribeUnityTool",
				"description": "Get full parameter schema for a Unity tool.",
				"inputSchema": map[string]any{
					"type": "object",
					"properties": map[string]any{
						"name": map[string]any{"type": "string"},
					},
					"required": []any{"name"},
				},
			},
			map[string]any{
				"name": "ExecuteUnityTool",
				"description": "Execute a Unity Editor tool by name. Long results return a text snapshot page; continue with ReadUnityToolResultPage(resultId, offset=page.nextOffset). resultOffset/resultLimit/resultMaxChars apply to completed result text, outside arguments. " +
					"On timeout or detach, the reply carries a callId; read the outcome with ExecuteUnityTool(name='GetToolCallResult', arguments={callId}) before retrying. Calls are never retried automatically.",
				"inputSchema": map[string]any{
					"type": "object",
					"properties": map[string]any{
						"name": map[string]any{"type": "string"},
						"arguments": map[string]any{
							"type":                 "object",
							"additionalProperties": true,
							"description": "Parameters as a JSON object. Keys must match the tool's parameter names; common target aliases " +
								"(gameObjectName/goName/name, avatarRootName/avatarName, titleContains/windowTitleContains) are read as " +
								"the tool's own name when unambiguous, with an Info line. Example: {\"gameObjectName\":\"MyObject\"}.",
						},
						"resultOffset":   map[string]any{"type": "integer", "default": 0, "minimum": 0},
						"resultLimit":    map[string]any{"type": "integer", "default": 50, "minimum": 1, "maximum": 200},
						"resultMaxChars": map[string]any{"type": "integer", "default": 8192, "minimum": 1024, "maximum": 32768},
						"leaseToken":     map[string]any{"type": "string", "description": "Credential from AcquireUnityLease, if a Bridge reservation is active."},
						"followSeconds": map[string]any{
							"type": "integer", "default": 0, "minimum": 0, "maximum": clientWaitCapSeconds,
							"description": "Bridge only. For ApplyScriptChanges or RunEditorScriptAsync, follow the original call through reloads or job completion for up to N seconds total. Only result lookups are repeated. 0 disables following. An earlier detachAfterSeconds wins.",
						},
						"detachAfterSeconds": map[string]any{
							"type": "integer", "default": 0, "minimum": 0, "maximum": maxDetachAfterSeconds,
							"description": "0 = wait for completion (up to 120 s). N>0: if the tool has not finished after N seconds, return its callId and state " +
								"instead of waiting; the call keeps running (a tool holding the main thread cannot be interrupted). " +
								"Use a value below your client's own timeout, e.g. 45.",
						},
					},
					"required": []any{"name", "arguments"},
				},
			},
			map[string]any{
				"name": "GetUnityAgentInfo",
				"description": "Report UnityAgent's own version, the Unity version and project, how many tools are " +
					"registered and reachable, which optional VRChat/avatar packages are installed, and how MCP is " +
					"wired up. Call once at session start: the tool surface differs between installs because optional " +
					"packages compile whole modules in or out, so a missing tool usually means a missing package.",
				"inputSchema": map[string]any{
					"type": "object",
					"properties": map[string]any{
						"detail": map[string]any{
							"type":        "string",
							"enum":        []any{"brief", "full", "connection"},
							"default":     "brief",
							"description": "'connection' returns JSON with the editor PID, project root, active scene and MCP settings. 'brief' gives a summary, and 'full' adds package versions, tool counts and render settings.",
						},
					},
					"required": []any{},
				},
			},
			map[string]any{
				"name": unityConnectionStatusTool,
				"description": "Check Bridge liveness and Unity readiness, including reconnects, compilation and dialogs. " +
					"Use waitSeconds during reloads or compilation to avoid repeated polling. If readiness is dialog_wait, use ExecuteUnityTool " +
					"with GetEditorState or AnswerModalDialog (dryRun=true) to inspect the dialog.",
				"inputSchema": map[string]any{
					"type":                 "object",
					"additionalProperties": false,
					"properties": map[string]any{
						"waitSeconds": map[string]any{
							"type": "integer", "default": 0, "minimum": 0, "maximum": maxUnityStatusWaitSeconds,
							"description": "0 returns immediately, even if Unity is offline. Wait up to N seconds for ready, dialog_wait or disconnected. Returns the latest status on timeout.",
						},
					},
				},
			},
		}, unityLeaseTools()...),
	}
}

func validJSONRPCID(raw json.RawMessage) bool {
	raw = bytes.TrimSpace(raw)
	if len(raw) == 0 || bytes.Equal(raw, []byte("null")) {
		return true
	}
	var value any
	decoder := json.NewDecoder(bytes.NewReader(raw))
	decoder.UseNumber()
	if err := decoder.Decode(&value); err != nil {
		return false
	}
	if err := decoder.Decode(&struct{}{}); err != io.EOF {
		return false
	}
	switch value.(type) {
	case string, json.Number:
		return true
	default:
		return false
	}
}

func (b *Bridge) handleToolsCallContext(w http.ResponseWriter, req rpcRequest, ctx context.Context, headerToken string) {
	var params struct {
		Name      string                     `json:"name"`
		Arguments json.RawMessage            `json:"arguments"`
		Meta      map[string]json.RawMessage `json:"_meta"`
	}
	if err := json.Unmarshal(req.Params, &params); err != nil {
		writeJSONRPCError(w, req.ID, -32602, "Invalid params", err.Error())
		return
	}
	if params.Name == "" {
		writeJSONRPCError(w, req.ID, -32602, "Invalid params", "tool name is required")
		return
	}
	if params.Name == unityConnectionStatusTool {
		// Unity rejects unknown arguments before running anything; this Bridge-local tool
		// follows the same rule so a call never silently drops what the caller sent. The
		// suggestion is Bridge-local: the generic -32602 hint points at DescribeUnityTool, which
		// does not know this tool and cannot answer when Unity is unreachable.
		wait, msg := unityStatusWait(params.Arguments)
		if msg != "" {
			writeJSONRPCError(w, req.ID, -32602, msg, toolFailure{
				Kind:        "json_rpc",
				Tool:        unityConnectionStatusTool,
				Reason:      msg,
				Suggestions: []string{fmt.Sprintf("Call GetUnityConnectionStatus with no arguments ({}) or waitSeconds (integer, 0 to %d).", maxUnityStatusWaitSeconds)},
			})
			return
		}
		b.writeUnityConnectionStatus(w, req.ID, ctx, wait)
		return
	}
	var metaToken string
	if value, ok := params.Meta[unityLeaseMetaKey]; ok {
		if err := json.Unmarshal(value, &metaToken); err != nil || metaToken == "" {
			writeJSONRPCError(w, req.ID, -32602, "Invalid Unity lease credentials", unityLeaseMetaKey+" must be a non-empty string.")
			return
		}
	}
	var envelopeToken string
	detachSecs := 0
	followSecs := 0
	if params.Name == "ExecuteUnityTool" || params.Name == "ExecuteUnityBatch" {
		var err error
		params.Arguments, envelopeToken, err = takeExecuteLeaseToken(params.Arguments)
		if err != nil {
			writeJSONRPCError(w, req.ID, -32602, "Invalid Unity lease credentials", err.Error())
			return
		}
	}
	if params.Name == "ExecuteUnityTool" {
		var err error
		// detachAfterSeconds is the Bridge's own: it decides when this handler stops waiting,
		// so it is taken out of the envelope before the call goes to Unity (#37).
		params.Arguments, detachSecs, err = takeExecuteDetachSeconds(params.Arguments)
		if err == nil {
			params.Arguments, followSecs, err = takeExecuteFollowSeconds(params.Arguments)
		}
		if err != nil {
			writeToolCallResult(w, req.ID, callResult{Error: "Invalid params", Reason: err.Error(), ErrCode: -32602, Data: err.Error()},
				effectiveToolName(params.Name, params.Arguments))
			return
		}
	}
	token, err := combineLeaseTokens(headerToken, metaToken, envelopeToken)
	if err != nil {
		writeJSONRPCError(w, req.ID, -32602, "Invalid Unity lease credentials", err.Error())
		return
	}
	if isUnityLeaseTool(params.Name) {
		b.handleUnityLeaseTool(w, req.ID, params.Name, params.Arguments, token)
		return
	}
	target := effectiveToolName(params.Name, params.Arguments)

	call := &pendingCall{
		ID:       generateID(),
		Tool:     params.Name,
		Args:     params.Arguments,
		Response: make(chan callResult, 1),
		Created:  time.Now(),
		Context:  ctx,
	}
	if followSecs > 0 {
		res := b.followScriptCall(call, target, token, followSecs, detachSecs)
		if ctx.Err() == nil {
			writeToolCallResult(w, req.ID, res, target)
		}
		return
	}
	if denial := b.admitUnityCall(call, token); denial != nil {
		writeToolCallResult(w, req.ID, *denial, target)
		return
	}

	if err := b.dispatchToUnity(call); err != nil {
		if ctx.Err() != nil {
			b.cancelPendingCall(call)
			return
		}
		if b.cancelPendingCall(call) {
			writeToolCallResult(w, req.ID, callResult{Error: "Dispatch failed", ErrCode: -32603, Data: err.Error()}, target)
		} else {
			select {
			case res := <-call.Response:
				writeToolCallResult(w, req.ID, res, target)
			case <-ctx.Done():
			}
		}
		return
	}

	timer := time.NewTimer(b.callTimeout)
	defer timer.Stop()
	var detachC <-chan time.Time
	// Unity answers listener-thread targets without a ledger entry, so a detach would leave a
	// callId that GetToolCallResult cannot find. They return within their own wait cap (50 s),
	// and InProc never detaches them either.
	if detachSecs > 0 && !answeredOffMainThread(target) {
		detachTimer := time.NewTimer(time.Duration(detachSecs) * time.Second)
		defer detachTimer.Stop()
		detachC = detachTimer.C
	}

	// consumeRacedResult answers with a result that won the race against a timer: the
	// call already left pending, so its answer is on (or about to be on) the channel.
	consumeRacedResult := func() {
		select {
		case res := <-call.Response:
			writeToolCallResult(w, req.ID, res, target)
		case <-ctx.Done():
		}
	}

	select {
	case res := <-call.Response:
		writeToolCallResult(w, req.ID, res, target)
	case <-ctx.Done():
		if b.cancelPendingCall(call) {
			log.Printf("[bridge] canceled call id=%s tool=%s because MCP request ended", call.ID, call.Tool)
			// Only mark it: a call already in Unity keeps its old fate (it runs). A call still in
			// queueWhenDown was dropped by cancelPendingCall and is never sent (#26).
			go b.detachFromUnity(call, "client_gone", false, false)
		}
		return
	case <-detachC:
		if !b.cancelPendingCall(call) {
			consumeRacedResult()
			return
		}
		// The caller asked for an early reply. The call is not aborted in Unity; its result goes
		// to Unity's ledger and the late result frame is dropped here (abandonedCalls).
		state := b.detachFromUnity(call, "detached", false, true)
		log.Printf("[bridge] detached call id=%s tool=%s state=%s after %ds", call.ID, call.Tool, state, detachSecs)
		writeDetachedResult(w, req.ID, target, call.ID, state, detachSecs)
	case <-timer.C:
		if !b.cancelPendingCall(call) {
			// A result may have won the race with the timeout and removed the
			// call from pending just before the timer fired. Consume it instead
			// of reporting a false timeout.
			consumeRacedResult()
			return
		}
		// Stop waiting, and abort the call only if Unity has not started it. No resend.
		state := b.detachFromUnity(call, "timeout", true, true)
		writeToolCallResult(w, req.ID, callResult{Error: "Timeout", ErrCode: -32001, CallID: call.ID, CallState: state,
			Data: timeoutData(target, formatCallLimit(b.callTimeout), call.ID, state)}, target)
	}
}

// formatCallLimit writes a time limit in milliseconds ("120000ms"), as ToolCallLedger.DescribeTimeout (C#) does.
func formatCallLimit(limit time.Duration) string {
	return fmt.Sprintf("%dms", limit.Milliseconds())
}

// listenerThreadTargets mirrors ListenerThreadTools (C#): the targets Unity answers off the main
// thread (FastArguments, AnswerModalDialog and the reader). Keep the two lists in step.
var listenerThreadTargets = map[string]bool{
	"GetEditorState":              true,
	"GetUIActionResult":           true,
	"GetIMGUIInspectionResult":    true,
	"ListModalAutoAnswers":        true,
	"AnswerModalDialog":           true,
	"GetVRChatBuildTestResult":    true,
	"GetVRChatAvatarUploadResult": true,
	"GetVRChatWorldUploadResult":  true,
	"GetJobResult":                true,
	"GetToolCallResult":           true,
}

// answeredOffMainThread reports whether Unity answers target on its listener thread. Such a call
// is never registered in Unity's call ledger, so detachAfterSeconds does not apply to it.
func answeredOffMainThread(target string) bool {
	// ToolResultRequest.IsReader matches the reader case-insensitively.
	return listenerThreadTargets[target] || strings.EqualFold(target, "ReadUnityToolResultPage")
}

// takeExecuteDetachSeconds removes ExecuteUnityTool's detachAfterSeconds from the envelope and
// validates it like Unity does: an integer (a whole JSON number) between 0 and
// maxDetachAfterSeconds. Absent means 0.
func takeExecuteDetachSeconds(rawArgs json.RawMessage) (json.RawMessage, int, error) {
	var fields map[string]json.RawMessage
	if json.Unmarshal(rawArgs, &fields) != nil {
		return rawArgs, 0, nil
	}
	raw, ok := fields["detachAfterSeconds"]
	if !ok {
		return rawArgs, 0, nil
	}
	invalid := fmt.Errorf("detachAfterSeconds must be an integer between 0 and %d.", maxDetachAfterSeconds)
	var number float64
	if err := json.Unmarshal(raw, &number); err != nil || bytes.Equal(bytes.TrimSpace(raw), []byte("null")) ||
		number != math.Trunc(number) || number < 0 || number > maxDetachAfterSeconds {
		return nil, 0, invalid
	}
	delete(fields, "detachAfterSeconds")
	args, err := json.Marshal(fields)
	return args, int(number), err
}

// explainCallState mirrors ToolCallLedger.Explain (C#): one shared phrase per ledger state.
func explainCallState(state string) string {
	switch state {
	case "running":
		return "Unity is still executing it; the result will be kept"
	case "queued":
		return "it has not started yet and will still run"
	case "cancelled_before_start":
		return "it never started and was cancelled; it will not run, so re-running it is safe"
	case "lost_on_reload":
		return "a domain reload discarded it"
	case "succeeded":
		return "it finished successfully"
	case "failed":
		return "it finished with an error"
	case "timed_out_then_succeeded":
		return "it finished successfully after the caller stopped waiting"
	case "timed_out_then_failed":
		return "it finished with an error after the caller stopped waiting"
	default:
		return "the Unity Editor did not report the call's state"
	}
}

// timeoutData is the -32001 error data. Identical in shape to ToolCallLedger.DescribeTimeout (C#).
func timeoutData(target, limit, callID, state string) string {
	return fmt.Sprintf("Tool '%s' did not complete within %s.\n"+
		"callId: %s\n"+
		"state: %s (%s)\n"+
		"Read the outcome with ExecuteUnityTool(name:'GetToolCallResult', arguments:{callId:'%s'}) before re-running '%s'. "+
		"The call is not retried automatically.",
		target, limit, callID, state, explainCallState(state), callID, target)
}

// detachedText is the early reply to a detached call. Identical to ToolCallLedger.DescribeDetached (C#).
func detachedText(target, callID, state string, seconds int) string {
	head := fmt.Sprintf("callId: %s\ntool: %s\nstate: %s (%s)\ndetachedAfterSeconds: %d\n",
		callID, target, state, explainCallState(state), seconds)
	if state == "cancelled_before_start" {
		return head + "Unity was not connected, so the call was still waiting in the Bridge; it was dropped and will not run."
	}
	return head + "The call was not cancelled. A tool that holds the Unity main thread cannot be interrupted; detaching only sends this reply early.\n" +
		fmt.Sprintf("Poll with ExecuteUnityTool(name:'GetToolCallResult', arguments:{callId:'%s', waitSeconds:%d}). ", callID, clientWaitCapSeconds) +
		fmt.Sprintf("Do not re-run '%s' until it reports a final state.", target)
}

// writeDetachedResult answers a detached call with its callId and state as an ordinary result.
// It is an error result only when the call was dropped before it started.
func writeDetachedResult(w http.ResponseWriter, id json.RawMessage, target, callID, state string, seconds int) {
	res := callResult{OK: true, Text: detachedText(target, callID, state, seconds), CallID: callID, CallState: state}
	if state == "cancelled_before_start" {
		res.Failure = &toolFailure{
			Kind: "tool", Tool: target, Reason: "The call was dropped before it started; it will not run.",
			Suggestions: []string{"Check GetUnityConnectionStatus, then run the tool again once Unity is connected."},
			CallID:      callID, CallState: state,
		}
	}
	writeToolCallResult(w, id, res, target)
}

func writeToolCallResult(w http.ResponseWriter, id json.RawMessage, res callResult, tool string) {
	if !res.OK && res.Failure == nil {
		writeJSONRPCError(w, id, res.ErrCode, res.Error, protocolToolFailure(tool, res))
		return
	}
	text := res.Text
	if !res.OK {
		text = res.Error
	}
	content := []any{map[string]any{"type": "text", "text": text}}
	if res.ImageBase64 != "" {
		mimeType := res.ImageMimeType
		if mimeType == "" {
			mimeType = "image/png"
		}
		content = append(content, map[string]any{"type": "image", "data": res.ImageBase64, "mimeType": mimeType})
	}
	result := map[string]any{
		"content": content,
		"isError": res.Failure != nil,
	}
	if res.Failure != nil {
		result["structuredContent"] = res.Failure
	}
	writeJSONRPCResult(w, id, result)
}

func writeJSONRPCResult(w http.ResponseWriter, id json.RawMessage, result any) {
	resp := rpcResponse{JsonRPC: "2.0", ID: id, Result: result}
	w.Header().Set("Content-Type", "application/json")
	_ = json.NewEncoder(w).Encode(resp)
}

func writeJSONRPCError(w http.ResponseWriter, id json.RawMessage, code int, message string, data any) {
	resp := rpcResponse{
		JsonRPC: "2.0",
		ID:      id,
		Error:   &rpcError{Code: code, Message: message, Data: data},
	}
	w.Header().Set("Content-Type", "application/json")
	_ = json.NewEncoder(w).Encode(resp)
}

// ─────────────────────────────────────────────────────────────────────────
// Misc helpers
// ─────────────────────────────────────────────────────────────────────────

var idCounter atomic.Uint64

func generateID() string {
	n := idCounter.Add(1)
	return fmt.Sprintf("c%d-%d", time.Now().UnixNano(), n)
}

// ─────────────────────────────────────────────────────────────────────────
// Entry point
// ─────────────────────────────────────────────────────────────────────────

// startupUnityPID prefers an explicit --unity-pid and otherwise reads the auto-spawn
// environment variable. A malformed value is ignored; the hello still supplies the PID.
func startupUnityPID(flagPID int, envPID string) int {
	if flagPID > 0 {
		return flagPID
	}
	pid, err := strconv.Atoi(strings.TrimSpace(envPID))
	if err != nil || pid <= 0 {
		return 0
	}
	return pid
}

func main() {
	flag.Parse()

	if *authToken == "" {
		fmt.Fprintln(os.Stderr, "ERROR: --token is required")
		os.Exit(2)
	}

	if *logFile != "" {
		f, err := os.OpenFile(*logFile, os.O_APPEND|os.O_CREATE|os.O_WRONLY, 0644)
		if err != nil {
			fmt.Fprintf(os.Stderr, "ERROR: open log file %s: %v\n", *logFile, err)
			os.Exit(2)
		}
		defer f.Close()
		log.SetOutput(io.MultiWriter(os.Stderr, f))
	}
	log.SetFlags(log.LstdFlags | log.Lmicroseconds)
	log.Printf("[bridge] UnityAgentBridge starting (public=%d internal=%d)", *publicPort, *internalPort)

	b := newBridge(*authToken)
	ownerPID := startupUnityPID(*unityPID, os.Getenv(unityPIDEnv))
	b.ownerUnityPID = ownerPID
	b.exitUnityPID = ownerPID
	if ownerPID > 0 {
		log.Printf("[bridge] watching Unity process pid=%d", ownerPID)
	}

	if err := b.startUnityTCPServer(fmt.Sprintf("127.0.0.1:%d", *internalPort)); err != nil {
		log.Fatalf("[bridge] unity TCP server failed: %v", err)
	}
	if err := b.startMCPHTTPServer(fmt.Sprintf("127.0.0.1:%d", *publicPort)); err != nil {
		log.Fatalf("[bridge] mcp HTTP server failed: %v", err)
	}

	grace := *idleQuitGrace
	if grace > 0 {
		log.Printf("[bridge] idle quit after %s with no living Unity owner, connection, or MCP activity", grace)
	} else {
		log.Printf("[bridge] idle quit disabled (--idle-quit=%s)", grace)
	}

	// Owner exit is independent of the idle grace and MCP traffic. Unity can exit before
	// its first hello, so auto-spawn also supplies the owner PID in the environment.
	go func() {
		ticker := time.NewTicker(ownerCheckInterval)
		defer ticker.Stop()
		for range ticker.C {
			if b.shouldQuitWhenOwnerExited(processAlive) {
				log.Printf("[bridge] owning Unity editor quit or exited — exiting")
				b.drainAfterOwnerExit(ownerExitDrainTimeout)
				os.Exit(0)
			}
		}
	}()

	// Maintenance loop: expire abandoned queued calls and apply the idle fallback for
	// legacy clients without a PID or editors that disabled MCP/released ownership.
	go func() {
		ticker := time.NewTicker(maintenanceInterval)
		defer ticker.Stop()
		for range ticker.C {
			if dropped := b.pruneStaleQueuedCalls(time.Now()); dropped > 0 {
				log.Printf("[bridge] discarded %d stale queued call(s) while Unity was away", dropped)
			}
			if b.shouldQuitWhenIdle(time.Now(), grace, processAlive) {
				log.Printf("[bridge] idle for more than %s with no living Unity owner or MCP activity — exiting", grace)
				os.Exit(0)
			}
		}
	}()

	// Block forever
	select {}
}
