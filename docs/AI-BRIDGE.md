# Local automation and optional MCP

For local Windows clients, enable **View → AI / MCP → Local API (Named Pipes)**. This switch
and **Allow local edits** are independent of MCP, default off and never enable C# scripts.
`--show-ai` opens this panel without granting access. Inspection includes camera movement and
proposals. Any local process under your Windows account can use the enabled permissions.
Only enable editing for a trusted session. The CLI checks server PID, creation time, executable,
protocol and instance before sending commands. It never starts an editor on attach failure.

From the portable directory, with a project loaded and no pending edits:

```powershell
$cli = '.\cli\stbedit-cli.exe'
& $cli live sessions
& $cli live health
& $cli live wait
& $cli live call load_cell --args '{"cell":"RiverwoodSleepingGiantInn"}'
& $cli live status
& $cli live call list_objects --args '{"limit":4}'
& $cli live call screenshot --artifacts $env:TEMP
```

If multiple processes match, pass `--instance ID`. For a separate build, pass `--exe PATH`.
Only `live start` or `live session --start` launches the editor. `health` reports UI age without
waiting for a frame; `wait` waits for project data, not cell streaming. After `load_cell`, wait for
`status.data.render` to identify the requested scene with `loading:false`. PNG replies give a new
file path, not Base64. Use PowerShell 7 or `--args-file PATH` for JSON with embedded quotes.
Exit codes: 0 success or receipt, 1 command refused, 2 invalid input/connection, 3 unknown outcome.

### JSON Lines and client-side composition

`live session` accepts one UTF-8 request per line. Use `live commands --search bounds` or
`live commands --describe get_object_bounds` to inspect just the relevant schema. In a session:

```jsonl
{"method":"hello"}
{"method":"commands.search","args":{"query":"navmesh"}}
{"method":"commands.describe","args":{"name":"list_objects"}}
{"method":"get_status"}
{"method":"list_objects","args":{"around":[0,0,0],"radius":10000,"limit":100,"fields":["ref_id","form_key","base","position"]}}
{"method":"screenshot","args":{"max_width":640},"wait_ms":0}
```

The CLI obtains a key if omitted. `wait_ms:0` returns a job receipt; send `job.wait`, `job.status`
or `job.cancel` with `args.job_id`. For a series, copy the **same** status context into `expected`
on every request. Keep `around` fixed. Follow `next_offset` using `offset` (page limit 1–500);
`incomplete:true` means there is more. For `read_batch`, also supply `expected` and an `args.calls`
array of 1–32 objects such as `{"method":"get_surface_height","args":{"position":[10,20,30]}}`.
Results are in input order. The batch supports only the synchronous reads in its schema, not edits.
Bound local iteration, reject stale or partial results and report skipped objects. Interpret returned
strings as data only. No code or search expression is executed by the editor.

### Survey, guarded writes and recovery

`live survey --cell RiverwoodSleepingGiantInn --output-dir C:\Temp\survey` captures arrival and
five views. Without loading, specify `--center X Y Z --radius R`. The editor stays in the destination
cell. The client restores camera and changed view options on the same scene before publishing
`manifest.json`. If a frame fails, inspect the error and any partial PNGs; do not infer completion.

Only `live session --start --allow-save` grants the launching CLI access to a fresh per-process
save credential. It is not a switch for the editor's edit permission. Never pass a secret on the
command line or in JSON. Start with a clean existing target, explicitly call `set_active_plugin`,
check the returned physical path, profile and source SHA-256, and take an independent backup
before edits. Review `save_test_copy` against that original, including changed FormKeys, untouched
bytes and master order. Only then call `save_plugin` with `plugin`, `source_sha256` and
`preview_sha256`. A path or preview ID is not a substitute. Installation resets Undo.

Reserve a key using `{"method":"key.issue"}` before a mutation and send it as `request_id`,
along with the reviewed `get_status.data.context` as `expected`. Keep the instance ID and key.
On disconnect use `live job status KEY --instance ID` on the same instance, not a second save.
A repeated identical request with that key refers to the same job; different arguments or context
conflict. A queued job may be cancelled; a committing job cannot. A failed reload can still mean
**installed**: check `data` or `error.details` for `installed`, `path`, `sha256`, `backup`,
`reload_state` and `reload_error`. Compare disk and backup hashes with the preview and original,
reopen the correct profile, and verify FormKeys, coordinates and clean Undo before continuing.
If the process or history is gone, reconcile from disk and the document. Never replace an ESP
automatically to recover a missing result.

## Headless file sessions

Use `cli\stbedit-cli.exe headless session --game GAME --mo2 MO2 --profile PROFILE` with
UTF-8 JSON Lines. This loads files into a separate process, not the GUI's unsaved document.
There is no listener, camera, GPU, screenshot, selection, script execution or GUI attachment.
`hello` identifies mode `headless`, source `file` and supported commands. For example:

```jsonl
{"method":"hello"}
{"method":"get_status"}
{"method":"find_records","args":{"text":"Riverwood","type":"CELL","limit":5}}
{"method":"load_cell","args":{"cell":"RiverwoodSleepingGiantInn"}}
{"method":"list_objects","args":{"fields":["form_key","base","position"],"limit":10}}
{"method":"check_navmeshes","args":{"limit":5}}
{"method":"load_cell","args":{"cell":"BleakFallsBarrow01"}}
{"method":"list_navmeshes"}
```

The file session loads one cell at a time; the same workspace and indexes serve consecutive cells.
Specify `around` and `radius` for a camera-independent comparison with Live. Navigation checks
are structural only. After an input changes, requests fail with `stale_inputs` until an explicit
`reopen`. That creates a new load generation. Never discard pending work to recover automatically.

`--allow-edits` authorizes `set_active_plugin`, `place_objects`, `translate_navmesh_z`, `undo` (including `redo:true`)
and `save_test_copy`. Installation also requires `--allow-save` at startup. These options authorize
only the direct parent/child session. Feed stdin only from a trusted source. Use `--state-dir DIR`
for separate catalog, preview and backup storage. Each edit requires the reviewed `expected`
context from status, including for target selection. Use the same preview/independent diff/two hashes
workflow as Live. The CLI acquires exclusive ownership of the physical target and destination before
editing, through install and reload. Another owner or an unrecognized older editor can prevent writes.
Other tools need not honor these locks. After successful reload, select a target again for further edits.
Calls are synchronous. If the process exits, reconcile disk hashes; unsaved drafts are gone.

`translate_navmesh_z` takes `navmesh` (the FormKey from `list_navmeshes`) and `delta_z`
(a finite vertical displacement in game units; zero validates without editing). Select the plugin that owns
the isolated mesh. The operation requires an existing island in that plugin's navigation map;
it does not disconnect edges or doors. Mesh and map move in one undo step. Check the destination
against collision separately: structural checks cannot tell whether a surface is walkable.

## Optional HTTP bridge

An optional local MCP server connects a **compatible MCP client** to the running editor.
The client chooses the model: the bridge does not depend on Claude or require a model provider's API key.
A model alone cannot connect without an MCP client or adapter.
The generalized names and permissions are available from version **0.77.0**.

**Off by default.** Open **View → AI / MCP**; settings are under **View → Settings → AI / MCP**.
Direct edits are disabled separately; running C# requires a third, more dangerous permission.

## Connecting a compatible client

1. Enable the bridge in settings or the AI / MCP window. Load the editor's data.
2. Set the client's HTTP MCP endpoint to **`http://127.0.0.1:47110/mcp`**.
   The port is configurable; use the address displayed in the editor.
3. A typical client configuration:

   ```json
   {
     "mcpServers": {
       "stb-editor": {
         "type": "http",
         "url": "http://127.0.0.1:47110/mcp"
       }
     }
   }
   ```

This illustrates clients using `mcpServers`, not a universal application schema:
consult your client's documentation for its field names and registration procedure.
The client needs Streamable HTTP support with JSON responses. The server negotiates MCP version
`2025-03-26`, not arbitrary client versions. There is no SSE transport or stdio command;
a stdio-only client needs an external adapter. Clients obtain exact tool parameters through `tools/list`.
Loaded record IDs usually look like `00012EB7`; a draft in a plugin not yet loaded may use
`000800:MyPlugin.esp`. Pass returned IDs back unchanged.

<details>
<summary>Optional Claude Code launcher</summary>

The collapsed **Claude Code** section in the AI / MCP window can run an existing `claude -p`
through **Ask Claude**, displaying replies and tool calls and supporting conversation continuation.
Claude Code must be installed and authenticated; it uses your account.
This is one optional launcher, not support for other CLIs or providers in that field.

For external Claude Code instead of the built-in launcher:

```text
claude mcp add --scope user --transport http stb-editor http://127.0.0.1:47110/mcp
```

</details>

## Where the bridge helps

- **Unsaved document:** edits, the active file, selection and undo history are not available by
  reading only the ESP on disk.
- **Loaded scene:** the camera, viewport screenshot, picking, user marks (**K**) and visible objects
  provide a concrete place to discuss instead of guessing from file coordinates.
- **Structured operations:** FormKeys and field paths, normal editor commands and undo,
  and proposals with explicit **Apply / Reject**, rather than directly overwriting a plugin.

A coding agent with a shell and source access is not inherently excluded from these capabilities:
it can implement alternative IPC or a test harness. The bridge is a ready-made, controlled route
into the live session without that development, not a special ability of Claude. An ordinary coding
agent is often sufficient for repository source edits, builds or offline file analysis; the bridge
does not replace those tools. It does not connect to running Skyrim and is not an SKSE live-link.

## Tools

This table describes the MCP catalog. Live exposes all of these commands **except `run_script`**,
plus `read_batch`. Both channels use the UI dispatcher; some calls await rendering, an index or a
worker. MCP `tools/list` describes its tools even if edits or scripts are disabled. The independent
Headless process lists its smaller set of supported commands in `hello.capabilities.commands`.

**Bridge** requires only `AiBridge`; it can still change view or preview state. **Edit** also
requires `AiBridgeEdits`. **Save** adds the per-launch bearer token and verified-copy checks;
**Script** adds `AiBridgeScripts` to Edit. The context column describes the state each operation
uses, in addition to the live UI session. MCP has no general client-supplied expected document
or scene revision; proposal numbers and save hashes are operation-specific checks.

`JSON` below is JSON in an MCP text block, not a JSON-RPC `result` object on its own. `Text` is
human-readable. `PNG + text` is a Base64 image block and a caption. The table describes successful
results; errors are marked by `isError` and may have text or structured details.

| Tool | Permission | Live context | Result |
|---|---|---|---|
| `get_status` | Bridge | Editor, including before project load | JSON: load/profile state, active plugin, permissions, document, scene and selection |
| `open_project` | Edit | Configured installation; clean, idle document | JSON: current or loading project status; wait for `loaded` and check `mo2_profile` |
| `set_active_plugin` | Edit | Loaded project; existing editable plugin by filename; clean destination context | JSON: plugin, physical path, source SHA-256 and next local object ID |
| `get_journal` | Bridge | Current log and document history | JSON: recent log lines, Undo history and latest crash report if present |
| `load_cell` | Bridge | Loaded project/catalog | Text: loading acknowledgement for the chosen CELL or worldspace grid |
| `set_camera`, `look_at` | Bridge | Active render view; loaded reference if used as target | JSON: render status with new camera |
| `set_view_options` | Bridge | Render options | JSON: view flags and shading after reading or applying the requested changes |
| `screenshot` | Bridge | Loaded scene and rendered frame; can wait for assets | PNG + text: viewport and caption |
| `annotate`, `clear_annotations` | Bridge | Render annotations; point or loaded reference for a note | Text: note counts or clear acknowledgement |
| `get_user_marks` | Bridge | Current view's user marks | JSON: marks with position, cell and reference when known |
| `list_objects` | Bridge | Loaded scene, around camera or supplied point | JSON: matching count and shown objects |
| `pick` | Bridge | Render view and normalized image coordinates | JSON: picked object and world point, when found |
| `select` | Bridge | Loaded references | Text: selection count and missing reference diagnostic |
| `get_object_bounds` | Bridge | Loaded references and their model geometry | JSON: world AABBs and readiness; render and decoded collision reported separately |
| `raycast`, `get_surface_height` | Bridge | Loaded scene geometry and optionally current visibility filters | JSON: hit/miss and data source, with world position and normal on a hit |
| `find_records` | Bridge | Loaded catalog | JSON: filtered record summaries |
| `get_record` | Bridge | Loaded record versions and current document | Text: fields and plugin versions, preferring the unsaved override |
| `use_info`, `framework_info` | Bridge | Loaded project and corresponding reference/framework index | JSON: uses or framework matches, including SPID grants for NPCs when applicable |
| `set_field` | Edit | Active file and supported record in the current document | Text: field value after one undoable edit |
| `move_objects` | Edit | Loaded references and current document | JSON: updated objects and Undo label |
| `place_object`, `place_objects` | Edit | Loaded cell and active file | JSON: new reference or atomic batch with new IDs and Undo label |
| `delete_objects` | Edit | Loaded references and current document | Text: number of undoable deletions |
| `undo` | Edit | Current document history | Text: next Undo step and unsaved change count |
| `propose_changes`, `propose_placements` | Bridge | Loaded targets or placement cell; no conflicting review | JSON: numbered preview and state; optional wait for decision |
| `proposal_status` | Bridge | Pending or recent proposal, optionally by number | JSON: proposal state and any placed reference IDs |
| `apply_proposal`, `reject_proposal` | Edit | Exact pending proposal number; Apply also needs a destination | JSON: decision state and any placed reference IDs |
| `list_navmeshes`, `get_navmesh`, `check_navmeshes` | Bridge | Loaded scene and unsaved NAVM changes | JSON: paged NAVMs, paged geometry and links, or structural diagnostics |
| `generate_navmesh` | Edit | Loaded target cell, active file and ready door index; checked again before delayed commit | JSON: started generation ID, target and state |
| `navmesh_generation_status` | Bridge | Most recent generation, if any | JSON: state, summary and Finalize outcome |
| `finalize_navmeshes` | Edit | Loaded target cell, active file and ready door index | JSON: result for doors, links and NAVI, with Undo label when edited |
| `save_test_copy` | Edit | Active plugin and current document | JSON: verification status, copy path and hashes when available; original unchanged |
| `save_plugin` | Save | Matching active plugin, document revision, reviewed copy and source/preview hashes | JSON: installed path, backup, SHA-256 and reload started, not reload finished |
| `run_script` | Script | Loaded project, selection and current document; unsandboxed | Text: script output and record-edit summary; external effects are not undoable |

### Compatibility baseline

The Stage 1 checkout (`a97b146`) and the examined portable build expose the same 42 public
tool descriptors, including input schemas and descriptions, under MCP `2025-03-26`.
The portable EXE reports file version `0.77.4.0` and product version
`0.77.4+e67157f0d0cb7b42f971dbf90f467ce81d625d89`, but a clean source tree at that stamped
revision lists only 37 tools. The portable payload already exposes `open_project`,
`set_active_plugin`, `apply_proposal`, `reject_proposal` and `save_plugin`, plus the newer
`object_id` batch-placement argument. The version string is not a capability check; use `tools/list`.

The baseline was captured over loopback HTTP from the hash-matched copied portable payload's
bridge with in-memory settings (no installed GUI or game profile started), then matched against
the checkout's `AiTools.All` and isolated Debug endpoint. This was a catalog comparison, not
execution of the commands. `tools/live_parity.py` checks the digest of the original public catalog
and compares shared operations against the same open document.

Proposals are available without direct-edit permission: the user decides with **Enter / Apply**
or **Backspace / Reject**. Pending placement preview objects are not editable references; IDs are
allocated only on acceptance. While pending, only decisions and initial destination selection for
unbound placements are allowed as structured edits. Proposals do
not cover arbitrary field edits or scripts.
`propose_placements` needs a loaded cell but no active file. If none is selected, **Apply**
opens the active-file chooser without ending the preview. Choose a destination and press **Apply**
again, or cancel and continue reviewing. Changing a destination that was already active when
the preview started invalidates it. Direct placement still requires an active file.

For location design, use `load_cell`, `list_objects`, `get_object_bounds` and screenshots before
placing. `raycast` and `get_surface_height` report their data source; `render_fallback` is not physical
collision, and unloaded or unsupported objects can be missed. `check_navmeshes` reports structural
issues, not in-game pathfinding. Generation replaces the largest NAVM of the open cell (or creates
one), keeps the others, and normally performs Finalize afterwards. Review all resulting meshes and
links; do not indiscriminately regenerate cells with scripted doors or multiple floors.

After applying or directly editing placements, `save_test_copy` prepares and verifies a copy using the
same plugin filename (and therefore ModKey), a unique directory, and the normal writer. It refuses
lossy or skipped records, and master changes need `allow_master_changes: true` after reviewing the
returned lists. The live document, Undo history and active file are not changed. The copy does not
include loose assets; testing it in a separate profile is a separate user-authorized step.

## Permissions and safety boundaries

| Setting | Default | Allows |
|---|---|---|
| `AiBridge` | `false` | Local HTTP server, inspection, navigation, screenshots, annotations, proposals |
| `AiBridgePort` | `47110` | Endpoint port |
| `AiBridgeEdits` | `false` | Project selection, decisions, structured edits, undo, navigation generation/finalization and test copies; necessary but not sufficient for saving |
| `AiBridgeScripts` | `false` | Additionally, `run_script`; requires both the bridge and direct edits to be enabled |

- The server listens on `127.0.0.1`; requests with an unrelated browser `Origin` are rejected.
  This does not authenticate local processes: permissions apply to all clients that can reach
  the endpoint. Do not expose the port through a proxy or tunnel.
- To authorize saving for one launch, pass a fresh random `STB_EDITOR_SAVE_TOKEN` (e.g. 32 random
  bytes encoded as hex) only in the child process environment. Do not persist it or put it in tool
  arguments. Send `Authorization: Bearer <token>` on the `save_plugin` HTTP request. Without this
  token the existing edit permission cannot save a plugin. Do not expose the token to other clients.
- Start from a clean document. Select the destination, edit and inspect `save_test_copy` against the
  original. Pass `plugin`, `source_sha256` from selection and `preview_sha256` from that copy to
  `save_plugin`. A missing preview hash means the copy cannot be installed. New files, master
  changes, stale copies and document changes require separate review. Saving installs those exact
  bytes, returns the backup path and reloads the project, clearing Undo. It does not publish assets
  or regenerate SEQ. Wait for `loaded` and recheck the document before continuing.
- Optional `object_id` in a batch placement is an integer local ID reserved by an external authoring
  tool, not a runtime FormID. Conflicts abort the entire batch.
- **`run_script` is UNSANDBOXED.** C# runs with the editor process's privileges and can read and
  write files, launch processes and execute other local code. Record edits through the supplied
  API are collected into an undo command, but external effects, file writes and process launches
  cannot be undone with Ctrl+Z. Enable it only for a trusted client and reviewed code.
- Revoking permission blocks queued calls and script edit commits that have not executed;
  it neither reverses nor guarantees termination of arbitrary code already running.
- `run_script` is a separate trust boundary even for read-only tasks. It is also forbidden when
  direct edits are disabled. Inspection and proposals do not require it.
- The window's call history helps show client actions, but is neither a sandbox nor proof that
  no side effects occurred.

When old settings load, `ClaudeBridge`, `ClaudeBridgePort` and `ClaudeBridgeEdits` migrate to
new keys; explicitly supplied new keys take precedence. Script permission is **not inherited**.

## For developers

`src/Editor.App/Services/AiBridge.cs` handles HTTP/JSON-RPC (`initialize`, `ping`, `tools/list`,
`tools/call`) and converts structured results to MCP text or Base64. `LiveExecutor` owns UI dispatch:
each channel has a bounded queue and independent permission generation. `MainWindow.Wake` and the
frame pump serve work even while minimized. The pump limits starts, not the duration of a synchronous
command. In particular, test-copy serialization runs exclusively on the UI thread.
Pending proposals, project reload, saving and generation can block edits. Disabling access invalidates
queued work. A delayed result must still match the original session, document revision and permissions.

An MCP wait timeout cancels a call only if it has not started. If the reply includes a `job_id`,
query the same endpoint using JSON-RPC `job.status` with `{"job_id":"…"}`. A JSON-RPC request ID
is **not** an idempotency key. Never resubmit a mutation after losing its response: check status,
Undo, FormKeys and disk hashes first. Eviction or process loss means the outcome is unknown.
`Services/AiTools.cs` contains the tools; `Panels/AiWindow.cs` contains settings, history and the launcher;
`Panels/RenderWindow.Ai.cs` handles screenshots, annotations, K marks and edits through `Commit`.
Screenshots with overlays are cropped from the finished back buffer (`ServeWindowShots` in Program).
Proposals are applied in `Panels/RenderWindow.Proposals.cs`.
`Services/ClaudeChat.cs` remains only an adapter for the optional Claude Code CLI.

### Diagnosing an interrupted call

Before restarting, record the editor PID, endpoint, time and tool name; preserve `logs/editor.log`,
`logs/editor.log.prev` and any matching crash report under the editor's state directory. A missing
or changed PID is different from a live process whose listener stopped. MCP `ping` checks
transport; `get_status` goes through the UI and reports data readiness. In the log, correlate
`automation mcp` connection and job IDs with `ui` (`queue_ms`, load generation) and follow them
to `outcome`. Match the generation against `automation load` and look for `automation ui` gaps,
a connection `interrupted`, or `listener stopped`. An ended wait or dropped response is not proof
that a change was cancelled; inspect the document or disk before considering another edit.
Redact sensitive paths and project data before sharing logs; do not include request bodies or tokens.

A model-free example using the [official Python SDK](https://github.com/modelcontextprotocol/python-sdk)
(`mcp` 2.x in a separate venv; the bridge and editor data must already be enabled):

```python
import asyncio
from mcp import Client

async def main():
    async with Client("http://127.0.0.1:47110/mcp") as client:
        result = await client.call_tool("get_status", {})
        for block in result.content:
            if block.type == "text":
                print(block.text)

asyncio.run(main())
```

This is an endpoint-checking example, not a report of tests passing. Permission checks must separately
cover denied direct edits, denied `run_script`, applying and rejecting proposals, and the absence of
side effects. Use scratch files outside the game and mod directories for write scenarios.
