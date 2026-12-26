"""Compare MCP and Live on one isolated Debug editor (Windows; prepare automation_lab first)."""

import base64
import hashlib
from contextlib import contextmanager
from http.client import HTTPConnection
import itertools
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import tempfile
import time

import automation_lab as lab
from live_smoke import check_png


FORBIDDEN = {'run_script', 'save_plugin', 'save_test_copy'}
EXTERIOR = 'WhiterunExterior10'
HAVOK = {'havok_triangle_mesh', 'havok_convex_hull'}
TITLE = 'Parity: two unsaved placements'


def equal(label, left, right):
    assert left == right, f'{label} differs: MCP={repr(left)[:600]}; Live={repr(right)[:600]}'
    return left


def until(label, probe, seconds=45):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        value = probe()
        if value:
            return value
        time.sleep(.15)
    raise AssertionError(f'Timed out waiting for {label}')


class Mcp:
    def __init__(self, port):
        self.http = HTTPConnection('127.0.0.1', port, timeout=40)
        self.ids = itertools.count(1)

    def rpc(self, method, **params):
        request_id = next(self.ids)
        self.http.request('POST', '/mcp', json.dumps(dict(jsonrpc='2.0', id=request_id, method=method, params=params)),
                          {'Content-Type': 'application/json', 'Accept': 'application/json, text/event-stream'})
        with self.http.getresponse() as response:
            assert response.status == 200, (method, response.status)
            reply = json.load(response)
        assert reply.get('id') == request_id and 'result' in reply, reply
        return reply['result']

    def call(self, tool, **args):
        assert tool not in FORBIDDEN, tool
        reply = self.rpc('tools/call', name=tool, arguments=args)
        assert not reply.get('isError'), (tool, args, reply)
        content = reply['content']
        if tool == 'screenshot':
            images = [item for item in content if item['type'] == 'image']
            assert len(images) == 1 and images[0]['mimeType'] == 'image/png'
            return base64.b64decode(images[0]['data'], validate=True)
        assert len(content) == 1 and content[0]['type'] == 'text', (tool, reply)
        text = content[0]['text']
        return json.loads(text) if text.startswith(('{', '[')) else text


class Live:
    def __init__(self, client):
        self.client = client

    def request(self, method, **args):
        assert method not in FORBIDDEN or method == 'run_script' and not args, method
        self.client.stdin.write(json.dumps(dict(method=method, args=args), ensure_ascii=False) + '\n')
        self.client.stdin.flush()
        line = self.client.stdout.readline()
        assert line, f'Live CLI exited while handling {method}'
        return json.loads(line)

    def call(self, method, **args):
        reply = self.request(method, **args)
        assert reply.get('state') == 'succeeded', (method, args, reply)
        return Path(reply['artifact']['path']) if method == 'screenshot' else reply['data']


@contextmanager
def live_client(command, env, scratch):
    with subprocess.Popen(command, env=env, cwd=scratch, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                          encoding='utf-8-sig') as client:
        # UTF-8 output can be read with or without a BOM; session input must have no BOM.
        client.stdin.reconfigure(encoding='utf-8')
        try:
            yield Live(client)
        finally:
            client.stdin.close()
            try:
                client.wait(timeout=5)
            except subprocess.TimeoutExpired:
                client.kill()
                client.wait(timeout=5)


def compare_catalog(mcp, live):
    tools = mcp.rpc('tools/list')['tools']
    legacy = {d['name']: d for d in tools}
    assert len(legacy) == len(tools)
    # Public tools/list captured from the pre-migration editor, including descriptions and nested schemas.
    digest = hashlib.sha256(json.dumps(tools, sort_keys=True, separators=(',', ':')).encode()).hexdigest()
    assert digest == '086dd7e59e0bda42d29510842c2ed1f93c901301b106a9945d33ff84c68102b7', digest
    hello = live.request('hello')
    names = hello['capabilities']['commands']
    assert hello['mode'] == 'live' and hello['capabilities']['edits'] and not hello['capabilities']['save']
    assert len(set(names)) == len(names) and set(names) == legacy.keys() - {'run_script'} | {'read_batch'}, (names, legacy.keys())
    for name in sorted(set(names) - {'read_batch'}):
        descriptor = live.call('commands.describe', name=name)
        schema = descriptor['input_schema']
        original = legacy[name]['inputSchema']
        assert descriptor['name'] == name and descriptor['description'] == legacy[name]['description'], name
        assert schema['type'] == original['type'] == 'object' and schema['additionalProperties'] is False, name
        assert schema.get('required', []) == original.get('required', []), name
        added = {'offset', 'fields'} if name == 'list_objects' else set()
        assert schema['properties'].keys() == original['properties'].keys() | added, name
    refusal = live.request('run_script')  # Empty arguments: no code is ever submitted.
    assert refusal['error']['code'] == 'unknown_command', refusal
    refusal = live.request('commands.describe', name='run_script')
    assert refusal['error']['code'] == 'unknown_method', refusal
    print(f'Catalog: {len(legacy)} MCP, {len(names)} Live (only run_script absent)', flush=True)


def ready(live, cell):
    def probe():
        s = live.call('get_status')
        view = s['render']
        return s if view and view['loaded_cell'] == cell and not view['loading'] else None
    return until(f'{cell} scene', probe)


def source(ray):
    return ray['hit']['source'] if ray['hit'] else None


def interior_geometry(both, live, objects):
    ids = list(dict.fromkeys(o['ref_id'] for o in objects))
    rendered = [o['ref_id'] for o in objects if o['model']]
    seen = set()
    for start in range(0, len(rendered), 128):
        bounds = both('get_object_bounds', ref_ids=rendered[start:start + 128])['objects']
        for entry in bounds:
            if entry['status'] not in {'ready', 'partial_model'} or entry['initially_disabled']:
                continue
            box = entry['collision_bounds'] or entry['render_bounds']
            if not box:
                continue
            category = 'havok' if entry['collision_bounds'] else 'render_fallback'
            if category in seen:
                continue
            ref = entry['ref_id']
            assert ref in ids and all(lo <= hi for lo, hi in zip(box['min'], box['max'])), entry
            common = dict(visible_only=False, max_distance=box['size'][2] + 8,
                          exclude_ref_ids=[rid for rid in ids if rid != ref])
            for i, j in ((.5, .5), (.25, .25), (.25, .75), (.75, .25), (.75, .75)):
                probe = [box['min'][0] + i * box['size'][0], box['min'][1] + j * box['size'][1], box['max'][2] + 4]
                args = dict(origin=probe, direction=[0, 0, -1], **common)
                ray = live.call('raycast', **args, include_render_fallback=category == 'render_fallback')
                if source(ray) not in (HAVOK if category == 'havok' else {'render_fallback'}):
                    continue
                assert ray['hit']['ref_id'] == ref, ray
                equal('interior raycast', both('raycast', **args, include_render_fallback=category == 'render_fallback'), ray)
                if category == 'render_fallback':
                    assert both('raycast', **args)['hit'] is None, ref
                seen.add(category)
                print(f'Interior: {source(ray)} on {ref}', flush=True)
                break
            if len(seen) == 2:
                break
        if len(seen) == 2:
            break
    assert seen == {'havok', 'render_fallback'}, f'Missing known vanilla interior geometry sources (observed {seen})'


def exterior_land(mcp, live, both):
    mcp.call('load_cell', cell=EXTERIOR)
    scene = ready(live, EXTERIOR)['render']
    assert not scene['interior'] and scene['worldspace']
    x, y = scene['camera_cell']
    ray = dict(position=[x * 4096 + 2048, y * 4096 + 2048, 32768], max_distance=65536, visible_only=False)
    excluded = []
    # Remove foreground objects one at a time; the next surface under this exact XY must be LAND.
    for _ in range(12):
        hit = live.call('get_surface_height', **ray, exclude_ref_ids=excluded)
        if source(hit) == 'terrain':
            break
        assert hit['hit'] and hit['hit']['ref_id'], hit
        excluded.append(hit['hit']['ref_id'])
    else:
        raise AssertionError(f'No LAND sample underneath {scene["loaded_cell"]}')
    height = both('get_surface_height', **ray, exclude_ref_ids=excluded)
    assert height['hit'] == hit['hit'] and height['hit']['land_id'] and height['hit']['cell'], height
    assert height['height'] == height['hit']['point'][2] and height['coverage']['terrain_cells_tested'] > 0, height
    print(f'Exterior: {EXTERIOR}, LAND {height["hit"]["land_id"]} at z={height["height"]}', flush=True)


def inspect_document(mcp, live, scratch, plugin):
    def both(tool, **args):
        original, current = mcp.call(tool, **args), live.call(tool, **args)
        if tool == 'list_objects':
            assert not current['incomplete'] and current['offset'] == 0 and current['next_offset'] is None
            current = {key: current[key] for key in original}
        return equal(tool, original, current)

    def status():
        m, l = mcp.call('get_status'), live.call('get_status')
        for key in ('context', 'unsaved_changes', 'next_undo', 'notes', 'user_marks'):
            equal(f'status.{key}', m[key], l[key])
        for key in ('loaded_cell', 'camera', 'selection'):
            equal(f'render.{key}', m['render'][key], l['render'][key])
        return l

    live.call('load_cell', cell=lab.CELLS[0])
    initial = ready(live, lab.CELLS[0])
    context = initial['context']
    assert initial['render']['interior'] and not initial['unsaved_changes'] and not initial['next_undo']
    live_png = live.call('screenshot', max_width=640, overlay=False)
    assert live_png.parent == scratch and live_png.is_file()
    mcp_png = scratch / 'mcp.png'
    mcp_png.write_bytes(mcp.call('screenshot', max_width=640, overlay=False))
    for path in (live_png, mcp_png):
        check_png(path)

    area = dict(around=initial['render']['camera']['position'], radius=10000, limit=500)
    listing = both('list_objects', **area)
    objects = listing['objects']
    assert len(objects) == listing['count'] > 0, listing['count']
    target = next(o for o in objects if o['type'] == 'STAT' and o['model'])
    base, ref = target['base_id'], target['ref_id']
    records = both('find_records', text=target['base'], type='STAT')
    assert any(r['id'] == base for r in records), target
    assert base in both('get_record', id=base, max_chars=1200)
    uses = both('use_info', id=base, limit=4)
    assert uses['count'] > 0 and uses['uses'], uses
    assert isinstance(both('framework_info', id=base)['references'], list)
    assert all(c.call('get_journal', lines=10, errors_only=True)['undo_history'] == [] for c in (mcp, live))
    meshes = both('list_navmeshes', limit=4)
    navmesh = meshes['navmeshes'][0]['form_key']
    page = both('get_navmesh', navmesh=navmesh, vertex_limit=3, triangle_limit=1)
    assert len(page['vertices']) == 3 and len(page['triangles']) == 1, page
    assert both('check_navmeshes', navmesh=navmesh, limit=4)['mesh_count'] == 1

    look = live.call('look_at', ref_id=ref, distance=300, yaw_deg=40, pitch_deg=-20)['camera']
    assert status()['render']['camera'] == look
    both('pick', x=.5, y=.5)
    options = both('set_view_options')
    assert mcp.call('set_view_options', markers=not options['markers']) == live.call('set_view_options')
    assert live.call('set_view_options', markers=options['markers']) == mcp.call('set_view_options')
    restored = {k: v for k, v in initial['render']['camera'].items() if k != 'fov_deg'}
    assert mcp.call('set_camera', **restored)['camera'] == status()['render']['camera'] == initial['render']['camera']
    live.call('select', ref_ids=[ref])
    assert [o['ref_id'] for o in status()['render']['selection']] == [ref]
    marks = both('get_user_marks')
    assert len(marks) == status()['user_marks'] == 0  # No input sent to the desktop.
    mcp.call('annotate', notes=[dict(ref_id=ref, text='MCP → Live')])
    assert status()['notes'] == 1 and both('get_user_marks') == marks
    live.call('clear_annotations')
    assert status()['notes'] == 0 and not status()['unsaved_changes']
    interior_geometry(both, live, objects)

    # Preview via MCP, apply via Live, then consume canonical draft FormKeys via MCP.
    offset = [round(target['position'][0] + 20, 1), *target['position'][1:]]
    proposal = mcp.call('propose_placements', title=TITLE, placements=[
        dict(base=base, position=target['position']), dict(base=base, position=offset)])
    assert proposal['status'] == 'pending' and not proposal['ref_ids'], proposal
    number = proposal['proposal']
    assert both('proposal_status', proposal=number)['status'] == 'pending'
    assert not status()['unsaved_changes']
    applied = live.call('apply_proposal', proposal=number)
    assert applied == both('proposal_status', proposal=number) and applied['status'] == 'applied', applied
    drafts = applied['ref_ids']
    assert len(set(drafts)) == 2 and all(re.fullmatch(r'[0-9A-Fa-f]{6}:' + re.escape(plugin.name), key) for key in drafts), drafts
    assert mcp.call('select', ref_ids=drafts) == 'selected 2', drafts
    edited = status()
    selected = edited['render']['selection']
    new_ids = {o['ref_id'] for o in selected}
    assert len(new_ids) == len(selected) == 2, selected
    assert new_ids.isdisjoint(o['ref_id'] for o in objects), selected
    assert all(o['base_id'] == base and o['modified'] for o in selected), selected
    assert {tuple(o['position']) for o in selected} == {tuple(target['position']), tuple(offset)}, selected
    assert edited['context']['document'] == context['document'] and edited['context']['revision'] > context['revision']
    undo_label = edited['next_undo']
    assert edited['unsaved_changes'] == 2 and undo_label.endswith(TITLE), edited
    # Log tails are expected to differ: every access logs the transport/job itself.
    journal = [c.call('get_journal', lines=10) for c in (mcp, live)]
    for entry in journal:
        assert entry['undo_history'] == [undo_label] and entry['unsaved_changes'] == 2 and entry['log'], entry
    mcp.call('undo')
    undone = status()
    assert undone['context']['document'] == context['document'] and undone['context']['revision'] > edited['context']['revision']
    assert not undone['unsaved_changes'] and not undone['next_undo'], undone
    assert both('list_objects', **area) == listing, 'Undo did not restore the interior listing'
    assert all(o['status'] == 'not_loaded' for o in both('get_object_bounds', ref_ids=drafts)['objects'])
    print(f'Shared document: selected canonical draft keys {drafts}, one MCP Undo restored the Live scene', flush=True)
    exterior_land(mcp, live, both)


def main():
    manifest = lab.verify()
    protected = lab.protected(manifest)
    scratch = Path(tempfile.mkdtemp(prefix='live-parity-', dir=lab.REPO / 'build'))
    print(f'Scratch: {scratch}', flush=True)
    editor = shutil.copytree(lab.DEFAULT_EDITOR.parent, scratch / 'Editor') / 'STBEditor.exe'
    cli = lab.REPO / 'src/Editor.Cli/bin/Debug/net10.0-windows/win-x64/stbedit-cli.exe'
    mo2 = shutil.copytree(lab.MO2, scratch / 'mo2')
    plugin = scratch / manifest['plugin']
    lab.audit_tree(mo2)
    mo2_before = {p: lab.snapshot(p) for p in mo2.rglob('*') if p.is_file()}
    assert lab.sha(plugin) == manifest['plugin_sha256']
    env = dict(os.environ, STB_EDITOR_STATE_DIR=str(scratch))
    env.pop('STB_EDITOR_SAVE_TOKEN', None)
    base = [str(cli), 'live']
    options = ['--exe', str(editor)]
    with socket.socket() as reservation:
        reservation.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        reservation.bind(('127.0.0.1', 0))
        port = reservation.getsockname()[1]
        settings = json.loads((lab.STATE / 'settings.json').read_text('utf-8'))
        settings.update(Mo2Folder=str(mo2), ActivePluginPath=str(plugin), AiBridge=True, AiBridgePort=port,
                        AiBridgeEdits=True, AiBridgeScripts=False, LocalApi=True, LocalApiEdits=True)
        (scratch / 'settings.json').write_text(json.dumps(settings), 'utf-8')
    gui = subprocess.Popen([str(editor), '--game', str(lab.GAME), '--open'], env=env, cwd=scratch)
    mcp = Mcp(port)
    instance = None
    try:
        def session_instance():
            assert gui.poll() is None, 'Scratch editor exited before opening Live'
            result = subprocess.run([*base, 'sessions', *options], cwd=scratch, env=env, capture_output=True, timeout=8)
            assert result.returncode == 0, (result.stdout, result.stderr)
            sessions = json.loads(result.stdout)['data']['sessions']
            return next((s['instance_id'] for s in sessions if s['pid'] == gui.pid), None)

        instance = until('the copied editor Live instance', session_instance)
        command = [*base, 'session', *options, '--instance', instance,
                   '--artifacts', str(scratch), '--timeout-ms', '35000']
        with live_client(command, env, scratch) as live:
            def loaded():
                s = live.call('get_status')
                return s if s['loaded'] and not s['loading'] else None
            status = until('scratch profile', loaded)
            assert status['mo2_profile'] == lab.PROFILE and status['active_file'] == plugin.name, status
            assert status['ai_may_change'] and not status['ai_may_run_scripts'] and not status['save_authorized_session']
            initialize = mcp.rpc('initialize', protocolVersion='2025-03-26', capabilities={}, clientInfo=dict(name='Live parity', version='1'))
            assert initialize['protocolVersion'] == '2025-03-26'
            mcp_status = mcp.call('get_status')
            for key in ('context', 'loaded', 'active_file', 'mo2_profile', 'ai_may_change', 'ai_may_run_scripts', 'save_authorized_session'):
                equal(f'initial {key}', mcp_status[key], status[key])
            chosen = live.call('set_active_plugin', plugin=plugin.name)
            assert Path(chosen['path']).resolve() == plugin.resolve(), chosen
            assert chosen['source_sha256'].lower() == manifest['plugin_sha256'], chosen
            compare_catalog(mcp, live)
            inspect_document(mcp, live, scratch, plugin)
    finally:
        mcp.http.close()
        gui.terminate()
        gui.wait(timeout=10)
        if instance and re.fullmatch(r'[0-9a-f]{32}', instance):
            # The discovery directory is per user; a forced stop can leave our own descriptor behind.
            (lab.local_appdata() / 'STBEditor' / 'sessions' / f'{instance}.json').unlink(missing_ok=True)
        assert {p: lab.snapshot(p) for p in mo2.rglob('*') if p.is_file()} == mo2_before, 'Scratch MO2 inputs changed'
        assert lab.protected(manifest) == protected, 'Installed profile/plugin or editor settings changed'
        assert lab.sha(lab.LAB / manifest['plugin']) == manifest['plugin_sha256'], 'Shared baseline plugin changed'

    subprocess.run([str(cli), 'collisiontest', str(lab.GAME)], cwd=scratch, env=env, timeout=15, check=True)
    print('MCP/Live parity passed; scratch and installed inputs unchanged.', flush=True)


if __name__ == '__main__':
    main()
