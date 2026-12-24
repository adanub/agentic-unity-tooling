# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

`agentic-unity-tooling` is a standalone, **publishable, project-agnostic** MCP toolset (package id
`com.adanub.unity-mcp`, MIT) for **observing and inspecting a running Unity Editor** from an AI agent:
console logs, compilation errors, profiler/memory data, frame-debugger events, and
scene/asset/prefab/project state. It is read-focused by design — the write paths are a script-compile
trigger, a small set of editor-state controls (console clear, selection set, scene-view focus,
profiler record on/off, frame debugger on/off, window show/close, play mode, scene open, menu item),
a memory snapshot capture (a file written into the project's `MemoryCaptures` folder), and, on macOS
only, real GUI gestures: pressing a modal dialog's button, and clicks, drags and key presses in the
editor's windows, each posted as an event into Unity's own queue so the window does all a person's
gesture does (the modifier keys held around a click or drag are the one exception, below). Each is marked mutating; no route edits a scene or an asset itself, and a gesture
changes one only as the same gesture by a person would.

**Keep this repo 100% generic.** It is vendored into private projects but is meant to be reused and
published on its own. Do **not** introduce names of any specific consuming project, game, or company into
code, comments, docs, or examples. Generic terms like "game client + game server" (for the multi-instance
case) are fine; concrete project names are not. Anything project-specific belongs in the consuming
project's skill wrapper, never here.

## Architecture

```
MCP client ──stdio──▶ server/ (Node MCP shim) ──HTTP 127.0.0.1:789x──▶ plugin/ (C# bridge inside Unity)
```

A Unity Editor cannot itself be an MCP stdio process, so the tool is split in two halves that must be kept
in sync:

- **`plugin/`** — Unity UPM package (`com.adanub.unity-mcp`), Editor-only (`Adanub.UnityMcp.Editor`
  asmdef). An `HttpListener` bridge (`McpBridgeServer.cs`) plus reflection-dispatched route handlers under
  `Editor/Commands/`. Depends only on `com.unity.nuget.newtonsoft-json`.
- **`server/`** — Node MCP stdio server (`src/index.js` + `bridge.js` + `instances.js` + `editorRecords.js`). ESM, Node ≥18,
  single dependency `@modelcontextprotocol/sdk`. Exposes `unity_*` tools that forward to the bridge.

### Route registration (the core extension pattern)

Routes self-register via reflection — there is **no central switch**. `McpRouteRegistry` scans the plugin
assembly for any `static object Method(JObject args)` decorated with `[McpRoute("route/path")]` and builds
an immutable route map (lazily, double-checked-locked, rebuilt fresh on each domain reload). Adding a tool
is therefore two self-contained edits:

1. **plugin**: a new `[McpRoute("foo/bar")]` static method in an `Editor/Commands/*.cs` command class
   (signature must be exactly `static object Foo(JObject args)` or it's rejected at scan time with a logged
   error).
2. **server**: a matching entry appended to the `TOOLS` array in `server/src/index.js` (`{ name, description,
   inputSchema, route, mutates? }`). `TOOLS` has no dispatch logic — it's pure data that the generic
   `CallToolRequestSchema` handler forwards by `route`.

The two sides are independent and must agree on the route string. See "Dev loop" below.

### Threading model (critical)

HTTP requests arrive on background `HttpListener`/`ThreadPool` threads, but **Unity APIs are main-thread-only**.
`McpBridgeServer.RunOnMainThread` marshals each handler onto the main thread via a queue pumped from
`EditorApplication.update`, blocking the request thread until it completes (bounded at 30 s). Handlers therefore
run on the main thread by default and may freely touch Unity APIs.

**Every wait ends on the event that says the awaited work is done; a time limit only bounds work that never
reports, and nothing sleeps, counts updates or asks again.** A route whose work must not start before its
answer is sent, because the work can end the bridge (`compile/request`), returns an `AnswerThenRun`: the
bridge sends the answer, then runs the work at the next editor update.

On macOS a modal dialog (`EditorUtility.DisplayDialog` and the like) runs its own event loop on the main
thread, which pumps no `EditorApplication.update` until the dialog closes, so the wait also ends as soon as
`MacOS/DialogEventLog` records a dialog opening, and at once when it holds one open as the wait starts. The
answer is an `error` with `dialogHoldsMainThread: true` and `workStarted`: work not started is cancelled and
never runs; work started (the work the dialog holds, such as a menu item that opened it) goes on once the
dialog is answered, and its result is not reported. The `dialog/list` and `dialog/press` routes run on the
request thread and reach the main thread through a run loop source (`MacOS/MainRunLoop`), which a dialog's
loop runs, so they answer while a dialog is open. The `ping` route runs on the request thread too and reads
only what `EditorIdentity` holds, because the server pings the editor before every call: a ping
waiting for the main thread would leave every tool, the dialog tools included, unanswered while a dialog
is open. `editor/playmode-wait`, which waits on the play-mode event on the request thread, also ends when a
dialog opens or is open, with `dialogHoldsMainThread: true`, since the transition waits for the dialog. The
memory snapshot status and diff routes read only files, so they answer as usual while a dialog is open.

`DialogEventLog` is the numbered record of every dialog opening and closing, observed from AppKit's window
notifications (`MacOS/WindowNotifications`), the latest 1000 kept, and kept in `SessionState` across a
domain reload. A request carrying `listDialogEvents: true` gets back `{ result, dialogEvents }`, listing the
events after the last one recorded as the request arrived; one carrying `dialogEventsAfterSequence` lists
the events after that number, which is how a tool that sends several requests lists its whole call. The
server sends the member with every request of a `mutates: true` tool, and prints the events after the
result.

A dialog is recorded only once its opening animation ends (`WindowNotifications`), well after its loop has
started, so a route that can see its own action finish while a dialog opens must not answer on that
alone. The gesture routes (`gesture/click`, `gesture/drag`) wait for each posted mouse event to be handled
(`Commands/HandledGuiEvents`). A drag's release is taken inside Unity's drag session, so the route posts a
marker event after it (`MacOS/PostedEvents`). A drop that opens a dialog (Unity refusing to restructure a
prefab instance) opens it inside the drop, and the dialog's loop takes the marker at once. The release
therefore counts as handled only once the marker is taken and an editor update has run after it, which a
dialog's loop holds back. `gesture/keys` waits for each key's `KeyDown` and `KeyUp` to be handled, then
until the view with keyboard focus has drawn (`Commands/WindowDrawWait`), before the next key: a window draws
what a key changed at its next repaint, and a rename field drops text typed before it is drawn. A handler or
a repaint that leaves through an exception (`GUIUtility.ExitGUI` throws one) reaches none of the callbacks
that follow it, so an event or repaint that began and did not report its end counts as ended at the next
editor update, which runs only once the event's handling has returned. In `gesture/keys` a modifier key reaches no window as an event of its
own (the key events carry its flag), so only its marker is waited for.

**The modifier keys held around a click or drag are pressed for the whole login session**
(`ObjectiveC.PostModifierKeyToSession`), never posted into Unity's queue: Unity takes a mouse event's
modifiers from the session's keyboard state and ignores the flags the event carries. This needs macOS's
Accessibility permission for the editor, without which the route refuses the call before the button goes
down. While they are held they reach whatever the person types too, so they are released as soon as the
gesture ends or stops.

The gesture routes, `dialog/press` and `window/row-location` run one at a time (`Commands/OneGestureAtATime`),
and refuse a call while another runs: posted events of two gestures would interleave in the editor's one
queue, a reveal would scroll the rows a drag aims at, and one gesture's cleanup clears the drag marker
another reads. A second call is refused rather than queued, because once the first has run it would act
on a window its caller never saw. Each takes the time its steps may take from the `waitMs` the server sends (`Commands/CallBudget`, the
tool's `budgetMs` in `index.js`), and each of its steps waits for at most what is left of it, while
`callBridge` waits for the budget plus 35 s. Two waits are outside the budget: the release after a stopped
mouse gesture or key press, at most 5 s, and the removal of the hooks a gesture or reveal adds to Unity
(`HandledGuiEvents`, `RowLocation`), at most 5 s once the run loop is reached. A gesture is not refused
for having little of its budget left: a step whose wait runs out leaves its events queued, and the answer's
`postedEventsMayStillAct` tells the caller to read the editor's state before sending it again. The removal goes through
`MainRunLoop.RunOrRunAtNextUpdate`, which a dialog's loop serves, and which falls back to the next editor
update when the main thread is busy, so a hook is left on until that update at the latest, after the call
has answered; each removal is safe to run twice. A mouse gesture that stops after its button went down
posts a release where it went down, and a key press that stops after a key went down posts the ups of the
key and modifiers it left down, so the editor is not left holding them. Whether the editor handled those
releases is read from their markers, except while a dialog is open, whose own loop takes every marker at
once, so then the answer says it is not known. An event posted and not yet handled stays in the editor's
queue and acts once the editor is free, so the answer says the gesture may still take effect
(`postedEventsMayStillAct`), and for a click the release where the button went down completes the click.

The exception is `[McpRoute(..., RunOnRequestThread = true)]`: the handler runs on the request thread, for a
route that waits for the editor's work (`compile/status`), so the editor doesn't block on the wait. **Such handlers must NOT touch
Unity APIs directly** — they call `RunOnMainThread` for each state snapshot, and must be declared on a type
with **no static initialiser that touches Unity** (the type's static ctor runs on the request thread on first
invocation). A route that waits on an editor event (`PlayModeWaitRoute`, `CompileStatusRoute`) reads state kept in a separate holder type that the event writes under a
lock and pulses (`PlayModeTransitions`, `CompileSessionEnd`); `McpBridgeServer`'s static ctor runs that holder's static ctor explicitly, on the main thread,
before `Start()`, because `[InitializeOnLoad]` order within one assembly is unspecified.

### Domain-reload survival

A recompile or play-mode entry triggers a Unity **domain reload** that tears down and rebuilds the plugin's
managed state mid-call. Both halves are built to ride this out, and changes must preserve it:

- **plugin**: `McpBridgeServer` is `[InitializeOnLoad]`; it `Stop()`s on `beforeAssemblyReload` and the static
  ctor restarts it on the next load. The compile *session* and captured compiler messages persist across the
  reload via `SessionState` (`ConsoleCommands.cs`).
- **The editor's record**: each editor keeps one file in `~/.adanub-unity-mcp/editors/`, named by its project
  path (`EditorRecord.cs`): its process, project, port and whether its bridge listens. The plugin writes
  "not listening" before the bridge refuses its first connection, "listening" only once it accepts them, and
  deletes the file when the editor quits.
- **server**: `callUnity` (`instances.js`) reads the target's record and sends the call to the port it names.
  While the record says the bridge does not listen, or when the connection fails, it waits for the records
  folder to change (`editorRecords.js`, one watch) or for the editor's process to end, and then reads the
  record again; so a call lands as soon as the reload has ended, on whatever port. A watch on macOS starts a
  moment after `fs.watch` returns, so it counts as started once it has reported a file written for that
  purpose. The tools that wait for work (compile, play mode, snapshot) send one wait, which the work's own
  event answers and which `callUnity` sends again when a reload drops it. Multi-call chains (compile
  request→status) pass `pinnedPath`, the project the first call reached. Every route must stay idempotent /
  harmlessly re-runnable because a call sent again runs again on the bridge, except one whose `TOOLS` entry says `sentOnce: true` (a
  gesture, a dialog press): `callUnity` sends it again only after the connection was refused, which shows
  the bridge never received it, and answers a connection dropped mid-call (the bridge stopping for an
  assembly reload the gesture itself caused) with an error saying it may have run.

### macOS interop (`plugin/Editor/MacOS/`)

The dialog and gesture routes call AppKit through the Objective-C runtime (`ObjectiveC.cs`); on another
operating system each answers with an error saying it works on macOS only, and no native code there is called. `ModalDialogs` reads
an open dialog (an `NSAlert`'s window: its title, message and buttons) on the main thread;
`WindowNotifications` observes AppKit's window notifications, from which `DialogEventLog` records each
dialog opening and closing; `MainRunLoop` runs a request thread's work on the main thread while a dialog's
loop holds it; `PostedEvents` posts an event into Unity's queue and learns, through AppKit's local event
monitor and a marker event, that the editor has taken it; `KeyboardLayout` finds the key and modifiers that
type each character on the current keyboard layout.

Three of them hand native code a pointer to a managed delegate: the run loop source's callback
(`MainRunLoop`), the notification observer's callbacks (`WindowNotifications`) and the event monitor's
handler (`PostedEvents`). Each is removed before every assembly reload (and when the editor quits),
because after the reload the pointer would name a delegate of the unloaded domain, which native code would
then call. A new piece of interop that registers a callback with native code is torn down the same way.

The `compile/request` trigger runs `AssetDatabase.Refresh()` at the editor update after its answer is sent
(deliberately **not** `delayCall`, which an unfocused editor can defer indefinitely) so it works with the
editor in the background.

### Multi-instance

Each editor binds the **first free port in 7890–7899**, so several editors run bridges side by side. The Node
shim finds them from their records ("Domain-reload survival"), persists a per-project selection
(`unity_select_instance`), and every forwarding tool accepts an optional per-call `port` that overrides the
selection for parallel-safe routing. A single discovered editor auto-selects. Selection state is keyed by
`CLAUDE_PROJECT_DIR` so two consuming projects' shims never clobber each other.

## Commands

```bash
# server deps (only build/install step — the plugin is compiled by Unity itself)
npm --prefix server install

# run the MCP server standalone (normally launched by the MCP client via stdio)
node server/src/index.js

# emit the read-only tool permission names for an allowlist (excludes mutates:true tools)
node server/src/index.js --list-readonly-tools
```

There is no linter or plugin build step, and the one test project is `tests/SnapshotReader.Tests` (headless, for the
engine-free snapshot code — see "Memory snapshots"). The plugin compiles when a Unity editor with the
package loaded recompiles; verify plugin changes by watching for the bridge's startup log
(`[Adanub MCP] Bridge started on http://127.0.0.1:789x/`) and exercising routes.

### Dev loop for a new/changed route

The running MCP **server** process and its registered tool list are stale until the MCP client restarts, but
the **bridge** picks up a route as soon as Unity recompiles the plugin. So test the route via **direct HTTP**
before restarting the client — this keeps edit → compile → probe inside one session:

```bash
curl -s -X POST http://127.0.0.1:7890/api/your/route -d '{"arg": 1}'
```

Only the MCP-level tool registration (the `TOOLS` entry) needs the client restart.

## Memory snapshots

`Commands/MemorySnapshotCommands.cs` holds three routes: `memory/snapshot` (main thread; starts a
capture with `MemoryProfiler.TakeSnapshot` and returns its path), `memory/snapshot-status` and
`memory/snapshot-diff` (request thread; they read files and touch no Unity API). The reading lives in
`plugin/Editor/Snapshot/` and is **engine-free** — no Unity types — because
`tests/SnapshotReader.Tests` compile-links it and runs headless, so a Unity type creeping in breaks
that build. `dotnet run --project tests/SnapshotReader.Tests` runs the synthetic snapshots and broken
files; add `-- <capture.snap> [editor-counts.json]` for a real capture, or `-- diff <before> <after>`.
The synthetic writer shares the reader's model of the format, so only a real capture proves the model —
the first real read caught its one mistake (an equal-size array's count is the LOW 32 bits of its
chapter header's ulong).

What the routes are built around, each measured:

- **A capture's file is its only record.** The start route returns the path at once; the status route
  reports finished when the file validates, so a capture survives a domain reload with no job state.
- **`TakeSnapshot` captures inside the call and runs its finish callback before returning.** A capture
  started inside that callback is accepted silently, never completes, and cancels every later capture
  ("Canceling snapshot, there is another snapshot in progress.") until a domain reload. Never start one
  from a callback; the routes never do.
- **`TakeSnapshot` deletes an empty directory at its path** and writes the capture in its place, so the
  start route refuses a path a directory holds.
- **D3D12 frees a disposed GPU buffer late**: a capture in the tick of the release still holds it, under
  the root `Rendering: D3D12GfxDevice`, until the GPU is done with it. Growth under that root alone is
  not a leak.
- **Owners match by name, not ID**: resource and object IDs change when something is recreated (a domain
  reload recreates render textures and large buffers), so the new-resource lists are noisy across a
  reload while the by-root totals are not. Root IDs of 0 or less are unrooted and zero-size GPU resources
  are skipped, as the Memory Profiler treats them. A never-bound GraphicsBuffer is a GPU resource under
  `Rendering: GraphicsBuffers`; a Persistent NativeArray is an allocation under
  `UnsafeUtility: Malloc(Persistent)`. An editor capture records no per-allocator allocation counts.
- **The default flags are NativeObjects + NativeAllocations**: every chapter the diff reads, about 45 MB
  for an editor, where the Memory Profiler window's default set (adding the managed heap and allocation
  stack traces) runs to about 1.5 GB.
- Unity 6.3 writes snapshot format version 17 (4-byte instance IDs; 8-byte from version 18).

## Mutating tools and the allowlist

Tools that change editor state carry `mutates: true` in `server/src/index.js`: `unity_console_clear`,
`unity_selection_set`, `unity_selection_focus_scene_view`, `unity_uitk_expand_inspector`,
`unity_uitk_set_foldout`, `unity_profiler_record`, `unity_compile_request`
(plus the orchestrated `unity_compile`), the Frame Debugger's `enable` / `event_data` / `disable`,
`unity_window_show` / `unity_window_close`, `unity_editor_playmode`, `unity_scene_open`,
`unity_editor_menu_item`, `unity_dialog_press`, `unity_row_location` (its reveal expands and scrolls the
window), `unity_click`, `unity_drag` and `unity_key_press`, and the memory snapshot capture (`unity_memory_snapshot`,
`unity_memory_snapshot_start`). `--list-readonly-tools` emits everything *except* these as
`mcp__adanub-unity-mcp__<name>` permission strings — consuming projects use that to auto-generate their
read-only allowlist instead of hand-maintaining it. When adding a state-changing tool, set `mutates: true`
so it's excluded from the safe set.

The same flag is what makes a tool list the modal dialogs that opened or closed while it ran: the server
(`DialogEventsOfOneCall` in `index.js`) asks the bridge for them on each of the call's requests and adds a
block after the result, none when no dialog opened or closed (the bridge side is under "Threading model").
A locally orchestrated tool that sends several requests passes one `DialogEventsOfOneCall` through all of
them.

## Version fragility

Console reading uses internal `UnityEditor.LogEntries` reflection (`ConsoleCommands.cs`) — there is no public
API for Unity's own console store. The reflection is resolved once and guarded: on a Unity upgrade that
renames those members it fails with a **specific** error naming the unbound member and the file to fix, rather
than silently. Target is Unity 6.x (`unity: "6000.0"` in `plugin/package.json`); other versions may differ in
the reflected members.

## Response size

The bridge hard-caps responses at 12 MB (`McpBridgeServer.ResponseHardLimitBytes`) and returns a
`response_too_large` error pointing at the pagination args. Handlers that can produce large output (scene
hierarchy, asset/search lists) **must** support and honour bounding args (`maxNodes`, `maxDepth`, `limit`,
`count`, `parentPath`); the cap is only the backstop.

## Code conventions

- **C# (plugin)**: namespace `Adanub.UnityMcp.Editor[.Commands]`; one command class per concern under
  `Editor/Commands/`; PascalCase members. Each command class is self-contained — never add a central
  dispatch/registry edit for a new route. Reflection-resolved internal-API access must degrade gracefully
  with a descriptive error, never an unguarded throw.
- **Scene objects are enumerated through `InspectionUtil.EnumerateSceneGroups` (or `SearchSceneObjects`
  on top of it), never `Object.FindObjectsByType` or `GameObject.FindGameObjectsWithTag`**:
  `FindObjectsByType` skips every object whose creator set `HideFlags.DontSave`, and
  `FindGameObjectsWithTag` returns active objects only, so a route built on either reports a scene
  without some of its objects. A route that reads scene objects returns them grouped by scene
  (`SceneGroup.Describe`). A route that takes one GameObject by `path` or `name` returns the
  `resolution` of `InspectionUtil.ResolveGameObject` (or of `ResolveByPath`, where the route takes
  only a path) as `resolved`, because either can match several
  objects; `selection/set`, which takes many paths, lists each ambiguous one under `ambiguousPaths`.
- **JS (server)**: ESM, `unity_*` tool names, `route` strings matching the plugin's `[McpRoute]`. Keep
  `index.js` declarative — the `CallToolRequestSchema` handler is generic; don't add per-tool branches there
  (the only locally-handled, non-forwarding tools are instance management and the orchestrated
  `unity_compile`, `unity_editor_playmode` and `unity_memory_snapshot`).
- The `plugin/` `.meta` files are **tracked** (it's a UPM package); don't gitignore them.

## Deliberately out of scope

Scene/asset *mutation* tools (this is observability, not "AI builds your scene"); driving a window's
controls by anything but a real gesture (an accessibility press action, a key sent to whichever
application is frontmost, an internal Unity call made in place of the gesture such as
`DragAndDrop.DropOnHierarchyWindow` instead of a drag), because only the gesture exercises what a
person's input does; gestures on any operating system but macOS; RenderDoc capture triggering (the trigger is one call, and everything that makes a capture
worth analysing — scene, camera, controls, naming — is the user's); the test runner and package-registry
search (both need results collected across editor frames from async Unity APIs — the request-thread
waiting half exists, but the cross-frame result plumbing does not; memory snapshots needed none, because a capture's
file is its record). See `README.md` for the rationale
before adding any of these. The frame debugger WAS on this list until per-draw batch-break reasons were
needed; `FrameDebuggerCommands.cs` is the reflection-only add the README anticipated, and its two
preconditions (the editor application must have OS focus for the Game view to render; per-event detail
is one re-render per event) are reported, never worked around.
