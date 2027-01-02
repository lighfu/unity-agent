# UnityAgentBridge (Go)

Out-of-process MCP HTTP endpoint that survives Unity domain reloads.

## Why

When UnityAgent runs its MCP server **inside the Unity Editor process** (InProc mode), every
script edit triggers a domain reload that tears down the HTTP listener mid-request. External
tools like Claude Code or Codex see their MCP connection drop whenever the AI writes a script.

This bridge process holds the MCP HTTP endpoint outside Unity. Unity connects to it as a TCP
client. When Unity reloads, the bridge stays alive, queues incoming tool calls, and resumes
delivery once Unity reconnects.

## Architecture

```
┌─────────────┐    HTTP POST   ┌──────────────┐    TCP+JSONL    ┌──────────────┐
│ MCP client  │ ─────────────→ │   Bridge     │ ←─────────────→ │ Unity Editor │
│ (Claude/etc)│                │   (this)     │                 │              │
└─────────────┘                └──────────────┘                 └──────────────┘
                                long-lived                       reloads, reconnects
```

- Public side: HTTP `POST /mcp` with Bearer token (matches existing AgentMCPServer.cs surface).
  `GET /mcp` SSE is intentionally not supported in P1 and returns 405.
- Internal side: TCP listener, line-delimited JSON, shared-secret hello

## Build

Prerequisite: **Go 1.21+**. Install via `winget install GoLang.Go` on Windows, or your
package manager / https://go.dev/dl/ elsewhere.

```powershell
# Windows (PowerShell)
cd Editor/Bridge~/UnityAgentBridge
./build.ps1            # builds win-x64 (current host)
./build.ps1 -All       # cross-builds for win-x64, osx-x64, osx-arm64, linux-x64
```

```bash
# Linux / macOS
cd Editor/Bridge~/UnityAgentBridge
./build.sh             # builds the host RID (linux-x64, osx-x64, or osx-arm64)
./build.sh --all       # cross-builds for all 4 supported RIDs
```

Output goes to `Editor/Bridge/bin/<rid>/UnityAgentBridge[.exe]`. The `Bridge~` source folder
has a trailing tilde so Unity ignores it during import; the `Bridge` folder (no tilde) is
imported and contains only the prebuilt binaries.

> **Note:** binaries are NOT checked into git. They are produced either by the build scripts
> above (for local dev) or by the CI release workflow (`.github/workflows/release-editor.yml`,
> which cross-builds all 4 RIDs into the VPM release zip). The `.meta` files are kept in git
> so Unity's GUIDs for the binary slots remain stable across releases.

## Run (manual / dev)

```powershell
./UnityAgentBridge.exe --token YOUR_TOKEN --internal-port 17801 --public-port 17800 --verbose
```

Unity will then connect over TCP and HTTP MCP clients can hit `http://127.0.0.1:17800/mcp`.

### Flags

| Flag | Default | Meaning |
| --- | --- | --- |
| `--token` | *(required)* | Shared secret for both the MCP Bearer auth and the Unity hello |
| `--public-port` | `17800` | HTTP port for MCP clients |
| `--internal-port` | `17801` | TCP port where Unity connects |
| `--unity-pid` | `$UNITY_AGENT_UNITY_PID` | Owning Unity editor process ID, also learned from an authenticated hello. The bridge exits when this process exits. Auto-spawn sets the environment variable instead of this flag |
| `--idle-quit` | `5m` | Exit after this long with no active reservation, no living Unity owner, no Unity connection, **and** no MCP client activity. `0` (or any negative value) disables this idle fallback; Unity process exit still stops the bridge |
| `--log` | *(none)* | Log file path. Empty = stderr only |
| `--verbose` | `false` | Verbose logging |

Durations accept Go syntax (`30s`, `5m`, `1h30m`). UnityAgent's auto-spawn does not pass
`--idle-quit`, so a bridge started from Unity uses the 5-minute default.

## Run (via UnityAgent)

In Unity:

1. UnityAgent → MCP Settings
2. Set `Server Mode` to `Bridge`
3. Enable `MCP Server`
4. The bridge is auto-spawned by `AgentMCPServerBootstrap` and Unity connects automatically

## Check whether Unity is ready

`GET /health` reports Bridge liveness. From an MCP client, call the Bridge tool
`GetUnityConnectionStatus` with empty arguments to check the Editor independently. The tool
responds during a disconnect and returns a JSON object in the result's text content.

To wait during compilation or a reconnect, pass `{"waitSeconds":30}`. The accepted range is
0 to 50 whole seconds. The default is 0 for an immediate reply. The Bridge reads its local status
until Unity reports `ready`, a `dialog_wait` needs attention, or an explicit shutdown results in
`disconnected`. The deadline returns the latest status. Always check `readiness` before continuing.
Waiting does not enqueue a Unity tool or hold an Editor reservation.

| `readiness` | When it appears |
| --- | --- |
| `ready` | Unity recently reported that its main thread can process tools |
| `waiting_for_connection`, `reconnecting`, `disconnected` | The Bridge is alive and has no Unity connection. `disconnectReason` records the last known cause when available |
| `starting`, `compiling`, `importing`, `play_mode_transition`, `busy` | The Editor is connected and reports work or a transition in progress |
| `dialog_wait` | The Editor detects a blocking dialog |
| `unknown` | The Editor is connected, but its readiness report is missing or at least three seconds old |

`unityConnected` reports the last observed transport state. `statusAgeMs` shows how long ago the
Bridge received the latest Editor report on that connection. `mainThreadAgeMs`, when present,
shows the age of the main-thread tick when the Editor sampled it.

For `dialog_wait`, call `ExecuteUnityTool` with `name=GetEditorState` to inspect the Editor state.
Use `ExecuteUnityTool` with `name=AnswerModalDialog` and `arguments={"dryRun":true}` to read the
message and buttons of a supported native dialog. Choose a button explicitly to answer it.

## Reserve the Editor for a workflow

Use `AcquireUnityLease` before a sequence such as syncing code, compiling, measuring and restoring
the project. Pass an `owner` label, a `purpose`, and optionally `ttlSeconds` (10 to 3600, default 300).
The Bridge issues a `leaseToken` once on acquisition. Send it as the `X-UnityAgent-Lease` header on
Unity calls, renewals and release requests. An MCP client that can edit request metadata can also
pass it in `params._meta["unityagent/leaseToken"]` on `tools/call`. If the client only supports
tool arguments, pass `leaseToken` in the outer `ExecuteUnityTool` arguments, alongside `name`
and `arguments`. The renewal and release tools also accept `leaseToken` as an argument.

Any authenticated client can use `GetUnityLeaseStatus` to see the owner label, purpose, expiration
and whether the lease is held or waiting for dispatched calls to finish. `GetUnityConnectionStatus`
and tool discovery also remain available. The Bridge reports unavailable reservations and
non-holder Unity calls as JSON-RPC error `-32004`. Acquisition fails while earlier Unity calls are
still queued or running. The owner label is supplied by the client. Possession of the lease token
authorizes the holder.

The lease survives domain reloads of the same Editor while the Bridge process is alive. Connecting
a different known Editor PID ends the lease. Renew it before it expires with `RenewUnityLease`
and call `ReleaseUnityLease` after restoration. Expiration or release
allows another client to acquire after earlier dispatched calls return or their Unity connection
closes. A transport interruption can leave a dispatched operation's outcome unknown. The reservation
covers Unity calls through this Bridge endpoint. Keep the reservation until any accepted background
jobs finish, and coordinate edits from the Unity UI and directly on disk with the same workflow.

The Python example accepts the lease token from `UNITY_AGENT_MCP_LEASE_TOKEN`. The following
PowerShell 7 example keeps it in the shell environment across separate CLI calls.

```powershell
$leaseReply = '{"owner":"validation-client","purpose":"sync, compile, measure and restore","ttlSeconds":600}' |
    python Tests~/mcp_call.py AcquireUnityLease -
if ($LASTEXITCODE -ne 0) { throw "Could not acquire the Editor lease." }
$lease = ($leaseReply | ConvertFrom-Json).content[0].text | ConvertFrom-Json
$env:UNITY_AGENT_MCP_LEASE_TOKEN = $lease.leaseToken
try {
    # Sync code, trigger compilation, verify the loaded version, measure and restore here.
    python Tests~/mcp_call.py GetPlayModeState
} finally {
    python Tests~/mcp_call.py ReleaseUnityLease
    Remove-Item Env:UNITY_AGENT_MCP_LEASE_TOKEN
}
```

## Verify the target and classify failures

Set `UNITY_AGENT_MCP_TOKEN` to the token for the selected local MCP endpoint. Run the example
from the repository root with Python 3. It initializes the named MCP client, authenticates the
request and calls `GetUnityAgentInfo` with `detail=connection` when invoked without a tool name.
The report includes the editor PID, absolute project path, active scene path, endpoint, and
authentication configuration. In Bridge mode, register the local `/mcp` URL and Bearer token
in the client configuration. Each running Unity project needs its own MCP ports.

```powershell
python Tests~/mcp_call.py --endpoint http://127.0.0.1:17800/mcp --expect-project 'C:\Unity\ProjectA' --expect-scene Assets/Main.unity
'{"name":"GetPlayModeState","arguments":{}}' | python Tests~/mcp_call.py --expect-project 'C:\Unity\ProjectA' ExecuteUnityTool -
```

The `--expect-project` and `--expect-scene` checks run before the named tool. The example
writes a JSON failure report to stderr and exits with a nonzero status.

| Exit status | Failure layer | MCP response |
| --- | --- | --- |
| `10` | HTTP or network | HTTP status outside the success range, or no HTTP connection |
| `11` | JSON-RPC | An `error` envelope or malformed JSON-RPC response. Tool-specific failures include `error.data` with `tool`, `reason` and `suggestions` |
| `12` | Tool execution | `result.isError` is `true`. `result.structuredContent` contains `tool`, `reason` and `suggestions` |
| `13` | Target verification | The connected Editor identity is missing or differs from the expected project or scene |
| `14` | Loaded-version verification | The report is missing or does not confirm the supplied expectations |

For example, an unknown tool name or invalid argument is a JSON-RPC error. A tool that accepts
the request and reports a missing scene target is an execution error. This distinction lets a
client decide which input to correct and whether it needs to verify the previous operation.

## Batch read-only queries

Use `SearchUnityTool` with `format="json"` and choose tools marked `batchable`.
Send one to eight queries to `ExecuteUnityBatch`. For example, to inspect the
current scene and check for recent console errors, send

```json
{"calls":[{"name":"GetSceneInfo"},{"name":"GetConsoleLogs","arguments":{"severity":"error","maxEntries":5}}]}
```

Supply any reservation's `leaseToken` once on the outer request. The Editor checks
permissions and arguments for every item in order. Each entry in `results` has an
`index`, `name` and `ok` flag. Read `text` or `snapshot` on success and `error` on
failure. A failed item does not cancel later queries. Use `ReadUnityToolResultPage`
to continue a paged response or an individual snapshot.

## Follow a compile or script job

For a single response that includes the final verdict or job result, set `followSeconds`
on the outer `ExecuteUnityTool` request. It accepts whole seconds from 0 to 50. Omitting
it or passing 0 keeps the usual single-call behavior. Only the Bridge supports this option.

```json
{"name":"ApplyScriptChanges","arguments":{},"followSeconds":45}
```

```json
{"name":"RunEditorScriptAsync","arguments":{"code":"return UnityEngine.Application.unityVersion;"},"followSeconds":30}
```

The time budget includes the first call, reloads and subsequent result lookups. A shorter
`detachAfterSeconds` takes precedence. The Bridge sends the original action once. It uses
the original call ID as `resumeId` for subsequent `ApplyScriptChanges` requests or as
`jobId` for `GetJobResult`. Each lookup uses the same reservation credentials and result
paging options. After a disconnect, automatic lookups require the same authenticated Editor
PID. A client disconnect stops tracking and does not terminate a running operation.

The Editor marks pending results in the Bridge protocol. Older Editors without this marker
may return the initial receipt. If the time budget expires, use the original ID in the
response to check the outcome before starting any new work.

## Recover a script operation after a reload

If the Bridge reports `-32003` during a reload, wait for the same Editor to reconnect. Use the original
`error.data.callId` in the corresponding `ExecuteUnityTool` request. For an interrupted
`ApplyScriptChanges` call, check the compilation verdict with
`{"name":"ApplyScriptChanges","arguments":{"resumeId":"<callId>"}}`. For a
`RunEditorScriptAsync` call, check the job with
`{"name":"GetJobResult","arguments":{"jobId":"<callId>"}}`.

If the client timed out before receiving an ID, use
`{"name":"GetToolCallResult","arguments":{}}` to find recent calls and their associated IDs.
The call history keeps 64 recent entries. Script imports retain the eight most recent runs,
and script jobs have their own retention limits. An operation interrupted before it started
may have no receipt. An unknown ID never selects a newer run. Verify what happened before
repeating any operation. An Editor restart clears these records.

## Verify what the Editor loaded

After compilation and any domain reload, call `VerifyLoadedVersion` through `ExecuteUnityTool`.
It reports the registered package's source, version and resolved path, the MVID and location of an
assembly loaded in the current Editor domain, and the import results for specified asset paths.
The report includes the Editor PID, Unity version, project and active scene. For scripts, it can
report the class and assembly Unity resolved. The check reads the current Editor state and leaves
compilation and imports to the workflow that requested them.

Pass `expectedPackagePath` or `expectedPackageVersion` to check the registered package,
`expectedMvid` to check the identity of the loaded assembly against the intended binary, and
`assetChecks` to check imported assets. Each asset entry is either a full Unity asset path or an
object with a `path` and optional `guid`, `mainType` or `scriptClass`. A match applies to the
expectations supplied by the caller. A report with `observed` provides evidence for comparison.

```json
{
  "name": "VerifyLoadedVersion",
  "arguments": {
    "packageName": "com.example.tools",
    "expectedPackagePath": "C:/Unity/ToolsCheckout",
    "assemblyName": "Example.Tools.Editor",
    "expectedMvid": "00000000-0000-0000-0000-000000000001",
    "assetChecks": [
      {
        "path": "Packages/com.example.tools/Editor/ExampleTool.cs",
        "scriptClass": "Example.Tools.Editor.ExampleTool"
      }
    ]
  }
}
```

Pass the same inner `arguments` object as JSON to `--require-loaded-version` in the Python example
to require the `matches_expectations` verdict before invoking the next tool. Each CLI invocation
can also use `--expect-project` and `--expect-scene` to verify the target project and scene.

## Wire protocol (Unity ↔ Bridge)

Each direction is line-delimited JSON. One object per line.

### Unity → Bridge

```jsonc
// handshake (must be first message); unityPid is optional for older clients
{"type":"hello","version":"1","token":"<shared-secret>","unityPid":12345}

// readiness report, sent only when the handshake acknowledgement advertises unityStatus
{"type":"unity_status","status":"ready","mainThreadAgeMs":15,"playMode":"edit"}

// tool result
{"type":"result","id":"<bridge-id>","ok":true,"text":"<output>"}
{"type":"result","id":"<bridge-id>","ok":true,"text":"<description>","imageBase64":"<encoded-image>","imageMimeType":"image/png"}
{"type":"error", "id":"<bridge-id>","code":-32000,"message":"...","data":"..."}

// reload notice (sent in beforeAssemblyReload, then connection closes)
{"type":"shutdown","reason":"domain_reload"}

// editor quit notice (owner PID remains tracked until the process exits)
{"type":"shutdown","reason":"editor_quit"}
```

### Bridge → Unity

```jsonc
// hello acknowledgement
{"type":"hello_ack","ok":true,"unityStatus":true}
{"type":"hello_ack","ok":false,"error":"bad token"}

// tool call dispatch
{"type":"call","id":"<bridge-id>","tool":"WriteFile","args":{...}}
```

## Lifecycle

- **Bridge spawn**: Unity's `AgentMCPServerBootstrap` checks for an existing `Library/UnityAgent/Bridge.lock`
  pid; if missing or stale, spawns a new process detached from Unity with `UNITY_AGENT_UNITY_PID`
  identifying the editor. Lockfile holds the bridge pid. The editor is tracked even before its first
  TCP hello. The PID travels in the environment rather than as `--unity-pid` because a binary that
  was not rebuilt after this flag was added would reject it and exit immediately; it ignores an
  unknown variable and only loses exit monitoring.
- **Domain reload**: Unity sends `shutdown`, closes TCP, restarts itself. Bridge keeps running.
  Calls that were **already sent to Unity** fail immediately with JSON-RPC error `-32003`
  (`Unity reloaded the app domain while this call was running`), because the Unity that
  received them no longer exists — waiting the 120 s timeout would only tell the caller
  "timeout", which it cannot tell apart from a slow tool or a hung editor. They are **not**
  re-sent: the usual victim is the call that triggered the reload (`RefreshAssetDatabase`),
  which would otherwise run twice. If the socket closes with no `shutdown` notice, the message
  is `Unity connection lost while this call was running` instead — treat that as a possible
  crash. Calls that arrived while Unity was away (never sent) are queued as before.
- **Unity reconnect**: After reload, Unity starts on the first `EditorApplication.update`, sends
  `hello` again, and the queue is flushed. Startup does not wait for Inspector-driven `delayCall`.
  While Bridge mode is enabled, a 200 ms timer calls Unity's thread-safe native `SignalTick`
  entry point to keep startup, reconnect supervision, and tool coroutines moving when the editor
  is unfocused. Socket readers also signal a tick on incoming calls. These signals do not execute
  tools on the timer thread or bring Unity to the foreground. If a Unity version removes this
  internal API, a warning is logged and ordinary Editor updates remain the fallback.
  If an MCP client cancels or disconnects while a call is still queued, that call is removed and
  will not execute after reconnect. Queued calls older than the 120 s per-call timeout are also
  **dropped instead of dispatched** — running them would execute a tool nobody is waiting for.
  Dropped calls are logged (`dropping stale queued call ...`). The same prune runs every 30 s while
  Unity is away, so the queue cannot grow without bound. Calls already sent to Unity cannot be
  withdrawn from the wire; their result is dropped if the MCP request has gone away.
- **Bridge death**: Unity's `AgentMCPServerBootstrap` keeps a supervisor on `EditorApplication.update`
  for the whole session, not just at startup. At startup it polls every 200 ms for ~5 s (the bridge
  is still coming up). If the connection is later lost — bridge killed, crashed, or idle-quit — it
  retries from 1 s with exponential backoff capped at 30 s, re-checking the lockfile and respawning
  the binary before each attempt. It never gives up permanently; recovery no longer needs a domain
  reload or a manual settings toggle.
- **Unity exit**: A normal quit sends `shutdown` with `editor_quit`. The bridge answers calls
  already sent to that Editor with `-32003` (`Unity editor quit while this call was running`),
  then starts shutting down on the next one-second check. Unity can wait for child processes
  during cleanup, so the bridge does not wait for the Editor process to exit. A replacement
  connection accepted before shutdown cancels the previous connection's quit notice.
  If Unity crashes or is forcibly terminated, the same check detects the process exit.
  MCP polling, in-flight requests and `--idle-quit 0` cannot prevent shutdown. The bridge
  answers every call still waiting with `-32003` and gives MCP handlers up to 2 s to write those
  answers, so clients see a JSON-RPC error rather than a connection reset. On Windows the bridge
  keeps a handle to the owner process, which stops the OS from reusing its PID for another
  process. Domain reload keeps the same live process
  and therefore does not stop the bridge. Exit monitoring also continues after MCP is disabled
  or switched to InProc, until the idle fallback stops the bridge first.
- **Idle quit**: As a fallback, Bridge exits after `--idle-quit` (default 5 m) with no Unity connection AND no MCP
  client activity, provided its owning Unity process is also gone. An authenticated `hello` with
  `unityPid` identifies that owner: a long reload or deferred background reconnect cannot kill
  the HTTP endpoint while Unity is still alive. A `shutdown` with any reason other than
  `domain_reload` or `editor_quit` (MCP disabled, switched to InProc) releases that owner, since nothing will
  reconnect. Older clients omitting `unityPid` keep the legacy idle behavior. Every authenticated `/mcp` request refreshes the timer, and a request still in
  flight blocks the quit outright. Pass `--idle-quit 0` to disable it.

## Limitations (P1)

- Only one Unity connection at a time
- `tools/list` advertises the four top-level Editor tools (SearchUnityTool, DescribeUnityTool, ExecuteUnityTool, GetUnityAgentInfo) and the Bridge-local `GetUnityConnectionStatus`. The Editor tool schemas are mirrored from `Handlers.HandleToolsList` on the C# side. The Bridge also forwards unlisted Editor tool calls when the caller already knows the name.
- No SSE channel (Claude Code falls back to plain POST)
- No OAuth discovery (Bearer token only)
- macOS / Linux binaries are unsigned

P2 will add SSE, OAuth discovery, multi-Unity tenant support.
