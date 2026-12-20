# AI / MCP: access to an open STB Editor session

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

| Tool | Purpose |
|---|---|
| `get_status` | Loaded MO2 profile (`mo2_profile`, null without MO2 or before loading), plugins, active file, unsaved changes, cell, camera, selection, marks; `ai_may_change` and `ai_may_run_scripts` |
| `screenshot` | Viewport screenshot with annotations and overlay; waits for models and textures to load |
| `set_camera`, `look_at`, `load_cell` | Camera, focus on an object, load a cell or world grid |
| `set_view_options` | Read/change markers, collision, navmesh, disabled objects, shading and other viewport display options without editing records |
| `list_objects`, `pick`, `select` | Nearby objects, object under a screenshot point, selection |
| `get_object_bounds` | World AABB from transformed model geometry and decoded collision, reported separately |
| `raycast`, `get_surface_height` | Ray or vertical floor query against loaded Havok collision and LAND; optional explicitly labelled render fallback |
| `move_objects`, `place_object`, `delete_objects`, `place_objects` | Structured object edits through normal undo commands; batch placement is all-or-nothing |
| `list_navmeshes`, `get_navmesh`, `check_navmeshes` | Loaded NAVM identities, paged geometry/links and diagnostics including unsaved edits |
| `generate_navmesh`, `navmesh_generation_status`, `finalize_navmeshes` | Start normal generation for the current cell, get its result, and finalize links/doors/NAVI |
| `open_project` | Load configured installation, optionally with an existing MO2 `profile`. Wait for `get_status.loaded` and check `mo2_profile` |
| `set_active_plugin` | Select a loaded editable `plugin` by name (default `STB.esp`) and return its path and SHA-256 |
| `apply_proposal`, `reject_proposal` | Decide only the pending `proposal` number, with edit permission |
| `save_plugin` | Install the reviewed preview with backup and reload; requires separate launch authorization |
| `save_test_copy` | Verify and write a separate, uniquely named test directory under `%LOCALAPPDATA%/STBEditor/previews`; never save the active file |
| `undo` | Undo or redo steps |
| `find_records`, `get_record`, `set_field` | Search, record fields, editing by path (`Name`, `Configuration.HealthOffset`, `Keywords[1]`) |
| `use_info`, `framework_info` | References and placements, SKSE framework configs, SPID for NPCs |
| `annotate`, `clear_annotations`, `get_user_marks` | Scene annotations and user K marks |
| `propose_changes`, `propose_placements`, `proposal_status` | Preview moves, rotations, deletions or a batch of new objects; user applies them as one undo step or rejects them |
| `get_journal` | Session log, undo history, latest crash report |
| `run_script` | Arbitrary C# through the existing ScriptHost, only with separate permission |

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
`tools/call`) and queues calls for the UI thread; `Pump` and `MainWindow.Wake` run between frames.
`Services/AiTools.cs` contains the tools; `Panels/AiWindow.cs` contains settings, history and the launcher;
`Panels/RenderWindow.Ai.cs` handles screenshots, annotations, K marks and edits through `Commit`.
Screenshots with overlays are cropped from the finished back buffer (`ServeWindowShots` in Program).
Proposals are applied in `Panels/RenderWindow.Proposals.cs`.
`Services/ClaudeChat.cs` remains only an adapter for the optional Claude Code CLI.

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
