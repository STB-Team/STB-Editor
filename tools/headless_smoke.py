"""File sessions on fresh copies only. Run after building the checkout Debug CLI and GUI."""
import argparse
import contextlib
import json
import os
from pathlib import Path
import shutil
import subprocess as sp
import time

import automation_lab as lab
from live_save_smoke import fixture, review

CLI = lab.REPO / 'src/Editor.Cli/bin/Debug/net10.0-windows/win-x64/stbedit-cli.exe'


class Session:
    def __init__(self, scratch, *, edits=False, save=False):
        options = [CLI, 'headless', 'session', '--game', lab.GAME, '--mo2', scratch / 'mo2',
                   '--profile', lab.PROFILE, '--state-dir', scratch / 'file-state']
        if edits:
            options.append('--allow-edits')
        if save:
            options.append('--allow-save')
        self.proc = sp.Popen(options, stdin=sp.PIPE, stdout=sp.PIPE, cwd=scratch)

    def send(self, method, args=None, **options):
        self.proc.stdin.write(json.dumps(dict(method=method, args=args or {}, **options)).encode() + b'\n')
        self.proc.stdin.flush()
        line = self.proc.stdout.readline()
        assert line, (method, self.proc.poll())
        return json.loads(line)

    def data(self, method, args=None, **options):
        reply = self.send(method, args, **options)
        assert reply['state'] == 'succeeded', (method, reply)
        return reply['data']

    def context(self):
        return self.data('get_status')['context']

    def edit(self, method, **args):
        return self.data(method, args, expected=self.context())

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.proc.stdin.close()
        self.proc.stdout.close()
        self.proc.wait(timeout=10)


@contextlib.contextmanager
def gui_session(scratch):
    exe = shutil.copytree(lab.DEFAULT_EDITOR.parent, scratch / 'gui') / 'STBEditor.exe'
    env = dict(os.environ, STB_EDITOR_STATE_DIR=str(scratch))
    env.pop('STB_EDITOR_SAVE_TOKEN', None)
    process = sp.Popen([exe, '--game', lab.GAME, '--open', '--cell', lab.CELLS[0]], cwd=scratch, env=env)
    try:
        def cli(*args):
            result = sp.run([CLI, 'live', *args, '--exe', exe], capture_output=True, timeout=30)
            return json.loads(result.stdout)
        for _ in range(90):
            assert process.poll() is None
            status = cli('status').get('data', {})
            if status.get('render') and not status['render']['loading']:
                break
            time.sleep(.1)
        assert status.get('mo2_profile') == lab.PROFILE, status
        yield cli
    finally:
        process.terminate()
        process.wait(timeout=10)


def reads(scratch, plugin):
    with gui_session(scratch) as live, Session(scratch) as file:
        before = live('status')['data']
        hello = file.send('hello')
        assert hello['mode'] == 'headless' and not hello['capabilities']['edits']
        assert file.send('screenshot')['error']['code'] == 'unsupported'
        assert file.send('set_active_plugin', {'plugin': plugin.name})['error']['code'] == 'permission_denied'
        initial = file.context()
        for cell in lab.CELLS:
            loaded = file.data('load_cell', {'cell': cell})
            assert loaded['editor_id'] == cell and file.context()['load'] == initial['load']
            objects = file.data('list_objects', {'limit': 3})
            assert objects['shown'] == 3 and objects['incomplete']
            key = objects['objects'][0]['base_id']
            assert key in file.data('get_record', {'id': key})
            assert file.data('find_records', {'text': cell, 'type': 'CELL'})[0]['editor_id'] == cell
            meshes = file.data('list_navmeshes')
            assert meshes['count'] and file.data('check_navmeshes')['mesh_count'] == meshes['count']
            print('File scene:', cell, loaded['cell'], objects['count'], meshes['count'])
            if cell == lab.CELLS[0]:
                args = json.dumps(dict(limit=3, around=[0, 0, 0], radius=10000))
                assert live('call', 'list_objects', '--args', args)['data']['objects'] == objects['objects']
                assert live('call', 'list_navmeshes')['data']['navmeshes'] == meshes['navmeshes']
        after = live('status')['data']
        assert before['context'] == after['context'] and before['render']['camera'] == after['render']['camera']
        profile = scratch / lab.PROFILE_DIR.relative_to(lab.LAB) / 'plugins.txt'
        raw = profile.read_bytes()
        profile.write_bytes(b'')
        assert file.send('list_navmeshes')['error']['code'] == 'stale_inputs'
        profile.write_bytes(raw)
        assert file.send('get_status')['error']['code'] == 'stale_inputs'
        assert file.data('reopen')['context']['load'] > initial['load']
        stat = plugin.stat()
        os.utime(plugin, ns=(stat.st_atime_ns, stat.st_mtime_ns + 2_000_000_000))
        assert file.send('find_records', {'text': 'Inn'})['error']['code'] == 'stale_inputs'


def contention(scratch, plugin):
    with gui_session(scratch) as live:
        assert live('status')['data']['active_file'] == plugin.name
        with Session(scratch, edits=True) as file:
            denied = file.send('set_active_plugin', {'plugin': plugin.name}, expected=file.context())
            assert denied['state'] == 'failed', denied
            assert file.data('get_status')['active_file'] is None
    with Session(scratch, edits=True) as file:
        file.edit('set_active_plugin', plugin=plugin.name)
        second = scratch / 'second'
        second.mkdir()
        shutil.copyfile(scratch / 'settings.json', second / 'settings.json')
        with gui_session(second) as live:
            assert live('status')['data']['active_file'] is None
            denied = live('call', 'set_active_plugin', '--args', json.dumps(dict(plugin=plugin.name)))
            assert denied['state'] == 'failed', denied
            assert not live('status')['data']['unsaved_changes']
        assert file.context()['plugin'] == plugin.name
    print('Both GUI/file ownership orders: OK')


def writes(scratch, plugin, interrupt=False):
    original = lab.sha(plugin)
    point = [10, 20, 30]
    payload = dict(title='File batch', placements=[dict(base='00000034', position=point)])
    with Session(scratch, edits=True) as file:
        assert file.send('save_plugin', {})['error']['code'] == 'permission_denied'
        assert file.send('set_active_plugin', {'plugin': plugin.name})['error']['code'] == 'stale_context'
    with Session(scratch, edits=True, save=True) as file:
        file.data('load_cell', {'cell': lab.CELLS[0]})
        selection = file.edit('set_active_plugin', plugin=plugin.name)
        assert Path(selection['path']).samefile(plugin) and selection['source_sha256'].lower() == original
        context = file.context()
        duplicated = [dict(payload['placements'][0], object_id=0x9000)] * 2
        assert file.send('place_objects', dict(payload, placements=duplicated), expected=context)['state'] == 'failed'
        assert context == file.context()
        job = file.data('key.issue')['request_id']
        placed = file.data('place_objects', payload, expected=context, request_id=job)
        assert file.data('place_objects', payload, expected=context, request_id=job) == placed
        assert file.send('reopen')['state'] == 'failed'
        assert file.edit('undo')['unsaved_changes'] == 0
        assert file.edit('undo', redo=True)['unsaved_changes'] == 1
        copy = file.edit('save_test_copy')
        preview = Path(copy['path'])
        assert preview.is_relative_to(scratch) and not copy['lossy_records']
        fid = review(plugin, preview, False)
        assert placed['ref_ids'] == [f'{fid & 0xFFFFFF:06X}:{plugin.name}']
        args = dict(plugin=plugin.name, source_sha256=selection['source_sha256'], preview_sha256=copy['preview_sha256'])
        for key in args:
            bad = dict(args, **{key: '0' * 64})
            assert file.send('save_plugin', bad, expected=file.context())['state'] == 'failed'
            assert lab.sha(plugin) == original
        file.edit('undo')
        file.edit('undo', redo=True)
        assert file.send('save_plugin', args, expected=file.context())['state'] == 'failed'
        copy = file.edit('save_test_copy')
        args['preview_sha256'] = copy['preview_sha256']
        context = file.context()
        key = file.data('key.issue')['request_id']
        if interrupt:
            # Leave stdout unread across replacement, change the disposable profile during reload,
            # and recover the real outcome through the original key, never via another install.
            line = dict(method='save_plugin', args=args, expected=context, request_id=key)
            file.proc.stdin.write(json.dumps(line).encode() + b'\n')
            file.proc.stdin.flush()
            for _ in range(1000):
                if lab.sha(plugin) != original:
                    break
                time.sleep(.005)
            assert lab.sha(plugin) == args['preview_sha256'].lower()
            profile = scratch / lab.PROFILE_DIR.relative_to(lab.LAB)
            (profile / 'plugins.txt').write_text('', encoding='utf8')
            stamp = lab.snapshot(plugin)
            assert file.proc.stdout.readline()
            outcome = file.send('job.status', {'job_id': key})
            assert outcome['error']['code'] == 'reload_failed', outcome
            receipt = outcome['error']['details']
            assert receipt['installed'] and receipt['reload_state'] == 'failed' and lab.sha(Path(receipt['backup'])) == original
            assert file.send('save_plugin', args, expected=context, request_id=key) == outcome
            assert lab.snapshot(plugin) == stamp
            print('Headless: installation retained after failed reload; no repeat')
            return
        receipt = file.data('save_plugin', args, expected=context, request_id=key)
        stamp = lab.snapshot(plugin)
        assert receipt['installed'] and receipt['reload_state'] == 'succeeded', receipt
        assert file.data('save_plugin', args, expected=context, request_id=key) == receipt and stamp == lab.snapshot(plugin)
        assert lab.sha(Path(receipt['backup'])) == original and lab.sha(plugin) == receipt['sha256'].lower()
        assert not file.data('get_status')['unsaved_changes'] and not file.data('get_status')['next_undo']
        assert file.context()['load'] > context['load']
    with Session(scratch, edits=True) as file:
        file.edit('set_active_plugin', plugin=plugin.name)
        file.data('load_cell', {'cell': lab.CELLS[0]})
        found = file.data('list_objects', {'around': point, 'radius': .1})['objects']
        assert [o['ref_id'] for o in found] == [f'{fid:08X}'] and found[0]['position'] == point, found
    print('Atomic placement, undo, verified install, deduplication, reopen and release: OK')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('stage', choices=['reads', 'contention', 'writes', 'reload-failure'])
    stage = parser.parse_args().stage
    manifest, scratch, plugin = fixture()
    protected = lab.protected(manifest)
    try:
        if stage == 'reload-failure':
            writes(scratch, plugin, interrupt=True)
        else:
            {'reads': reads, 'contention': contention, 'writes': writes}[stage](scratch, plugin)
    finally:
        assert lab.protected(manifest) == protected and lab.sha(lab.LAB / manifest['plugin']) == manifest['plugin_sha256']
