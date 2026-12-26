"""Exercise the local API against an independent automation_lab fixture. No HTTP, no write permission."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time
import zlib
import struct
import automation_lab as lab


def check_png(path):
    with open(path, 'rb') as image:
        assert image.read(8) == bytes.fromhex('89504e470d0a1a0a')
        data = bytearray()
        while True:
            size, kind = struct.unpack('>I4s', image.read(8))
            value = image.read(size)
            assert zlib.crc32(kind + value) == int.from_bytes(image.read(4), 'big')
            if kind == b'IHDR':
                width, height = struct.unpack('>II', value[:8])
                assert width > 0 and height > 0
            elif kind == b'IDAT':
                data.extend(value)
            elif kind == b'IEND':
                break
        assert len(set(zlib.decompress(data))) > 16
        print(f'{width}x{height} PNG: {path}')


def main():
    manifest = lab.verify()
    before = lab.protected(manifest)
    scratch = Path(tempfile.mkdtemp(dir=lab.REPO / 'build'))
    editor = shutil.copytree(lab.DEFAULT_EDITOR.parent, scratch / 'Редактор с пробелами') / 'STBEditor.exe'
    cli = lab.REPO / 'src/Editor.Cli/bin/Debug/net10.0-windows/win-x64/stbedit-cli.exe'
    settings = json.loads((lab.STATE / 'settings.json').read_text('utf8'))
    settings.update(LocalApi=True, LocalApiEdits=False, AiBridge=False)
    (scratch / 'settings.json').write_text(json.dumps(settings), 'utf8')
    base = [cli, 'live']
    options = ['--exe', editor]

    def run(*args, code=0):
        result = subprocess.run([*base, *args, *options], capture_output=True, timeout=30)
        assert result.returncode == code, (args, result.returncode, result.stdout, result.stderr)
        return json.loads(result.stdout.decode('utf-8-sig'))

    assert run('status', code=2)['error']['code'] == 'no_session'
    env = dict(os.environ, STB_EDITOR_STATE_DIR=str(scratch))
    env.pop('STB_EDITOR_SAVE_TOKEN', None)
    gui = subprocess.Popen([editor, '--game', lab.GAME, '--open'], env=env, cwd=scratch)
    try:
        for _ in range(50):
            if run('sessions')['data']['sessions']:
                break
            assert gui.poll() is None
            time.sleep(.1)
        print(run('health'))
        assert run('job', 'status', '0' * 32, code=3)['error']['code'] == 'outcome_unknown'
        instance = run('sessions')['data']['sessions'][0]['instance_id']
        assert run('health', '--instance', instance)['state'] == 'succeeded'
        assert run('health', '--instance', '0' * 32, code=2)['error']['code'] == 'no_session'
        data = run('wait')['data']
        assert data['mo2_profile'] == lab.PROFILE and not data['ai_may_change']
        assert run('call', 'undo', code=1)['error']['code'] == 'permission_denied'
        with subprocess.Popen([*base, 'session', *options, '--artifacts', scratch], stdin=subprocess.PIPE, stdout=subprocess.PIPE) as client:
            def call(method, expected=None, **args):
                request = dict(method=method, args=args)
                if expected is not None:
                    request['expected'] = expected
                client.stdin.write(json.dumps(request, ensure_ascii=False).encode() + b'\n')
                client.stdin.flush()
                return json.loads(client.stdout.readline().decode('utf-8-sig'))
            try:
                assert call('load_cell', cell=lab.CELLS[0])['state'] == 'succeeded'
                for _ in range(180):
                    status = call('get_status')['data']
                    if status['render'] and not status['render']['loading']:
                        break
                    time.sleep(.1)
                assert status['render'] and not status['render']['loading']
                objects = call('list_objects', limit=4)['data']
                assert objects['shown'] == 4
                print(status['render']['title'], objects['count'])
                context = status['context']
                fields = ['ref_id', 'form_key']
                first = call('list_objects', context, fields=fields, limit=2)['data']
                assert first['incomplete'] and first['next_offset'] == 2
                second = call('list_objects', context, fields=fields, offset=first['next_offset'], limit=2)['data']
                rows = first['objects'] + second['objects']
                assert all(sorted(row) == sorted(fields) for row in rows)
                assert [o['ref_id'] for o in rows] == [o['ref_id'] for o in objects['objects']]
                assert call('list_objects', limit=501)['error']['code'] == 'invalid_arguments'
                assert call('list_objects', dict(context, revision=context['revision'] + 1), offset=2)['error']['code'] == 'stale_context'
                batch = [{'method': 'get_object_bounds', 'args': {'ref_ids': [r['ref_id']]}} for r in rows]
                results = call('read_batch', context, calls=batch)['data']['results']
                assert [r['objects'][0]['ref_id'] for r in results] == [r['ref_id'] for r in rows]
                assert call('read_batch', context, calls=batch * 9)['error']['code'] == 'invalid_arguments'
                assert call('read_batch', context, calls=[{'method': 'undo', 'args': {}}])['error']['code'] == 'invalid_arguments'
                assert call('list_objects', limit='не число')['error']['code'] == 'invalid_arguments'
                assert call('list_objects', unknown=True)['error']['code'] == 'invalid_arguments'
                shot = call('screenshot', max_width=640)
                assert shot['state'] == 'succeeded', shot
                check_png(shot['artifact']['path'])
                assert not call('get_status')['data']['unsaved_changes']
            finally:
                client.stdin.close()
        assert 'AI bridge: listening' not in (scratch / 'logs/editor.log').read_text('utf8')
    finally:
        gui.terminate()
        gui.wait(timeout=10)
        assert lab.protected(manifest) == before
        assert lab.sha(lab.LAB / manifest['plugin']) == manifest['plugin_sha256']


if __name__ == '__main__':
    main()
