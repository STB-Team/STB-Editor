"""Install only in a fresh copy of the automation lab; verify the exact bytes independently."""
import collections
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess as sp
import tempfile
import time
import automation_lab as lab


def records(path):
    # The fixture has no master shifts. Compare complete on-disk records, including compression.
    raw = path.read_bytes()
    result = {}
    def walk(start, end):
        while start < end:
            tag, length, _, fid = struct.unpack_from('<4sIII', raw, start)
            if tag == b'GRUP':
                assert length >= 24 and start + length <= end
                walk(start + 24, start + length)
                start += length
            else:
                assert fid not in result and start + 24 + length <= end
                result[fid] = (tag, raw[start:start + 24 + length])
                start += 24 + length
        assert start == end
    walk(0, len(raw))
    return result


def review(source, preview, nav):
    assert lab.read_header(source)[1] == lab.read_header(preview)[1]
    old, new = records(source), records(preview)
    assert all(new.get(k) == v for k, v in old.items() if k != 0)
    extra = {k: new[k][0].decode('ascii') for k in new.keys() - old.keys()}
    counts = collections.Counter(extra.values())
    print('Untouched:', len(old) - 1, 'differences: 0; added:', counts, flush=True)
    assert counts['REFR'] == 1 + int(nav) and counts['CELL'] == 1 and counts['NAVM'] == int(nav) and counts['NAVI'] == int(nav), extra
    assert set(counts) <= {'REFR', 'CELL', 'NAVM', 'NAVI'}
    if nav:
        assert extra[0x539F3] == 'NAVM' and extra[0x13419] == 'REFR'
        assert b'XNDP' + struct.pack('<HI', 8, 0x539F3) in new[0x13419][1]
    fid, = [k for k, sig in extra.items() if sig == 'REFR' and k >> 24 == 2]
    assert b'NAME' + struct.pack('<HI', 4, 0x34) in new[fid][1]
    return fid


def fixture():
    manifest = lab.verify()
    scratch = Path(tempfile.mkdtemp(dir=lab.REPO / 'build'))
    mo2 = shutil.copytree(lab.MO2, scratch / 'mo2')
    plugin = mo2 / (lab.LAB / manifest['plugin']).relative_to(lab.MO2)
    lab.independent(plugin)
    assert lab.sha(plugin) == manifest['plugin_sha256']
    settings = json.loads((lab.STATE / 'settings.json').read_text('utf8'))
    settings.update(LocalApi=True, LocalApiEdits=True, AiBridge=False, Mo2Folder=str(mo2), ActivePluginPath=str(plugin))
    (scratch / 'settings.json').write_text(json.dumps(settings), 'utf8')
    print('Run:', scratch, flush=True)
    return manifest, scratch, plugin


def run(nav=True, disconnect=False):
    manifest, scratch, plugin = fixture()
    before = lab.protected(manifest)
    editor = shutil.copytree(lab.DEFAULT_EDITOR.parent, scratch / 'editor') / 'STBEditor.exe'
    cli = lab.REPO / 'src/Editor.Cli/bin/Debug/net10.0-windows/win-x64/stbedit-cli.exe'
    common = ['--exe', editor]
    client = sp.Popen([cli, 'live', 'session', '--start', '--allow-save', '--settings-dir', scratch,
                       '--game', lab.GAME, '--cell', lab.CELLS[0], *common], stdin=sp.PIPE, stdout=sp.PIPE)

    def send(method, args=None, **options):
        wire = json.dumps(dict(method=method, args=args or {}, **options), ensure_ascii=False).encode() + b'\n'
        client.stdin.write(wire)
        client.stdin.flush()
        return json.loads(client.stdout.readline())

    def call(method, args=None, **options):
        reply = send(method, args, **options)
        assert reply['state'] == 'succeeded', (method, reply)
        return reply['data']

    def ready():
        for _ in range(300):
            data = call('get_status')
            if data['loaded'] and data['render'] and not data['render']['loading']:
                assert data['mo2_profile'] == lab.PROFILE
                return data
            time.sleep(.1)
        raise TimeoutError('No settled scene')

    try:
        hello = send('hello')
        assert hello.get('capabilities', {}).get('save'), hello
        status = ready()
        assert not status['unsaved_changes']
        selected = call('set_active_plugin', {'plugin': plugin.name})
        assert Path(selected['path']).samefile(plugin) and selected['source_sha256'].lower() == manifest['plugin_sha256']
        original = lab.sha(plugin)
        assert send('set_active_plugin', {'plugin': str(plugin)})['state'] == 'failed'
        position = status['render']['camera']['position']
        payload = {'title': 'Тест копии', 'placements': [{'base': '00000034', 'position': position}]}
        proposal = call('propose_placements', payload)['proposal']
        assert send('apply_proposal', {'proposal': proposal + 1})['state'] == 'failed'
        context = call('get_status')['context']
        request = call('key.issue')['request_id']
        apply = dict(request_id=request, expected=context)
        result = call('apply_proposal', {'proposal': proposal}, **apply)
        assert call('apply_proposal', {'proposal': proposal}, **apply) == result
        assert send('apply_proposal', {'proposal': proposal + 1}, **apply)['error']['code'] == 'conflict'
        assert send('undo', expected=context)['error']['code'] == 'stale_context'
        call('undo')
        assert call('get_status')['unsaved_changes'] == 0
        call('undo', {'redo': True})
        if nav:
            meshes = call('list_navmeshes')
            generated = call('generate_navmesh')
            assert generated['status'] == 'completed' and generated['finalized'], generated
            print('NAVM:', meshes['count'], generated, call('check_navmeshes', {'limit': 0}), flush=True)
        copy = call('save_test_copy')
        assert copy['saved'] and not copy['lossy_records'] and copy['preview_sha256'], copy
        preview = Path(copy['path'])
        assert preview.is_relative_to(scratch) and not preview.samefile(plugin)
        fid = review(plugin, preview, nav)
        assert result['ref_ids'] == [f'{fid & 0xFFFFFF:06X}:{plugin.name}'], (fid, result)
        commit = dict(plugin=plugin.name, source_sha256=selected['source_sha256'], preview_sha256=copy['preview_sha256'])
        for name in commit:
            invalid = dict(commit, **{name: '0' * 64})
            assert send('save_plugin', invalid)['state'] == 'failed' and lab.sha(plugin) == original
        assert send('save_plugin', dict(commit, path=str(plugin)))['error']['code'] == 'invalid_arguments'
        no_secret = sp.run([cli, 'live', 'call', 'save_plugin', '--args', json.dumps(commit), *common], capture_output=True)
        assert no_secret.returncode == 1 and lab.sha(plugin) == original
        commit_context = call('get_status')['context']
        key = call('key.issue')['request_id']
        if disconnect:
            # Drop the original client during reload. Disable only this disposable profile's
            # copy after replacement so the fresh-winner check cannot report a successful reload.
            wire = dict(method='save_plugin', args=commit, expected=commit_context, request_id=key)
            client.stdin.write(json.dumps(wire).encode() + b'\n')
            client.stdin.flush()
            for _ in range(1000):
                if lab.sha(plugin) != original:
                    break
                time.sleep(.005)
            assert lab.sha(plugin) == lab.sha(preview)
            client.kill()
            client.wait(timeout=5)
            profile = scratch / lab.PROFILE_DIR.relative_to(lab.LAB)
            (profile / 'plugins.txt').write_text('', encoding='utf8')
            stamp = lab.snapshot(plugin)
            for _ in range(20):
                reply = sp.run([cli, 'live', 'job', 'wait', key, '--wait-ms', '1000', *common], capture_output=True, timeout=10)
                outcome = json.loads(reply.stdout)
                if outcome['state'] not in ('running', 'committing'):
                    break
            assert outcome['error']['code'] == 'reload_failed', outcome
            receipt = outcome['error']['details']
            assert receipt['installed'] and receipt['reload_state'] == 'failed', receipt
            assert lab.sha(Path(receipt['backup'])) == original and lab.snapshot(plugin) == stamp
            print('Dropped connection; independent client recovered installation and failed reload:', receipt)
            return
        receipt = call('save_plugin', commit, expected=commit_context, request_id=key)
        assert receipt['installed'] and receipt['reload_state'] == 'succeeded', receipt
        assert lab.sha(Path(receipt['backup'])) == original and lab.sha(plugin) == lab.sha(preview) == receipt['sha256'].lower()
        stamp = lab.snapshot(plugin)
        assert call('save_plugin', commit, expected=commit_context, request_id=key) == receipt
        assert lab.snapshot(plugin) == stamp
        clean = ready()
        assert clean['unsaved_changes'] == 0 and not clean['next_undo']
        placed = call('list_objects', {'around': position, 'radius': 1})['objects']
        assert [p['position'] for p in placed if p['ref_id'] == f'{fid:08X}'] == [position], placed
        if nav:
            assert call('list_navmeshes')['count'] == meshes['count']
        print('Reload, clean Undo, one reference, hashes and deduplication OK:', receipt)
    finally:
        client.stdin.close()
        client.wait(timeout=10)
        # Only processes with the unique scratch executable qualify.
        sessions = json.loads(sp.check_output([cli, 'live', 'sessions', *common]))['data']['sessions']
        for session in sessions:
            os.kill(session['pid'], 15)
        assert lab.protected(manifest) == before
        assert lab.sha(lab.LAB / manifest['plugin']) == manifest['plugin_sha256']


if __name__ == '__main__':
    import argparse
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--disconnect', action='store_true')
    run(disconnect=parser.parse_args().disconnect)
