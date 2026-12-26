"""Exercise live survey with a real editor and an independent automation_lab profile copy.

From the checkout after building Editor.App and Editor.Cli (Debug):
    python tools/live_survey_test.py
"""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time

import automation_lab as lab
from live_smoke import check_png


ANGLES = [(180, -20), (270, -20), (0, -20), (90, -20), (0, -85)]
VIEWS = ['north', 'east', 'south', 'west', 'overhead']


def main():
    fixture = lab.verify()
    protected = lab.protected(fixture)
    scratch = Path(tempfile.mkdtemp(prefix='survey-test-', dir=lab.REPO / 'build'))
    print(f'Survey scratch: {scratch}', flush=True)
    editor = shutil.copytree(lab.DEFAULT_EDITOR.parent, scratch / 'Редактор с пробелами') / 'STBEditor.exe'
    cli = lab.REPO / 'src/Editor.Cli/bin/Debug/net10.0-windows/win-x64/stbedit-cli.exe'
    lab.require(editor.is_file() and cli.is_file(), 'Build the checkout Editor.App and Editor.Cli first')
    mo2 = shutil.copytree(lab.MO2, scratch / 'mo2')
    plugin = scratch / fixture['plugin']
    state = scratch / 'state'
    state.mkdir()
    settings = json.loads((lab.STATE / 'settings.json').read_text('utf8'))
    settings.update(Mo2Folder=str(mo2), ActivePluginPath=str(plugin), LocalApi=True, LocalApiEdits=False,
                    AiBridge=False, AiBridgeEdits=False, AiBridgeScripts=False)
    (state / 'settings.json').write_text(json.dumps(settings), 'utf8')
    env = dict(os.environ, STB_EDITOR_STATE_DIR=str(state))
    env.pop('STB_EDITOR_SAVE_TOKEN', None)

    def run(*args, code=0):
        result = subprocess.run([cli, 'live', *args, '--exe', editor], capture_output=True, timeout=60, env=env)
        assert result.returncode == code, (args, result.returncode, result.stdout, result.stderr)
        return json.loads(result.stdout.decode('utf-8-sig'))

    def call(method, **args):
        return run('call', method, '--args', json.dumps(args))['data']

    def unchanged(before, flags):
        after = run('status')['data']
        for key in ('context', 'unsaved_changes', 'next_undo'):
            assert after[key] == before[key], (key, before[key], after[key])
        assert after['render']['camera'] == before['render']['camera']
        assert call('set_view_options') == flags

    def verify_survey(reply, directory, count):
        report = reply['data']
        manifest = directory / 'manifest.json'
        assert Path(report['manifest_path']) == manifest
        assert json.loads(manifest.read_text('utf8')) == report
        views = report['views']
        assert [view['name'] for view in views] == (['arrival'] if count == 6 else []) + VIEWS
        assert [(view['camera']['yaw_deg'], view['camera']['pitch_deg']) for view in views[-5:]] == ANGLES
        assert len({tuple(view['camera']['position']) for view in views[-5:]}) == 5
        assert len(list(directory.iterdir())) == count + 1
        for i, view in enumerate(views, 1):
            artifact = view['artifact']
            path = directory / f'{i:02}-{view["name"]}.png'
            assert Path(artifact['path']) == path and artifact['mime'] == 'image/png'
            assert path.stat().st_size == artifact['size']
            with path.open('rb') as image:
                assert image.read(8) == bytes.fromhex('89504e470d0a1a0a')
                assert image.read(8) == bytes.fromhex('0000000d49484452')
                assert 0 < int.from_bytes(image.read(4), 'big') <= 640
        return report

    gui = subprocess.Popen([editor, '--game', lab.GAME, '--mo2', mo2, '--profile', lab.PROFILE,
                            '--open', '--cell', lab.CELLS[0]], env=env, cwd=scratch)
    try:
        for _ in range(75):
            assert gui.poll() is None
            if run('sessions')['data']['sessions']:
                break
            time.sleep(.1)
        ready = run('wait')['data']
        assert ready['mo2_profile'] == lab.PROFILE and not ready['ai_may_change']
        for _ in range(75):
            before = run('status')['data']
            if before['render'] and not before['render']['loading']:
                break
            time.sleep(.1)
        assert before['render']['loaded_cell'] == lab.CELLS[0] and not before['render']['loading']
        position = before['render']['camera']['position']
        call('set_camera', position=position, yaw_deg=-23.75, pitch_deg=8.5)
        flags = call('set_view_options', markers=True, collision=True, disabled=True,
                     cell_borders=True, highlight_actors=False, shading='Unlit')
        before = run('status')['data']
        from_open = ['--center', *map(str, position), '--radius', '120', '--max-width', '640']

        directory = scratch / 'five views'
        report = verify_survey(run('survey', *from_open, '--output-dir', directory), directory, 5)
        assert report['loaded_cell'] == lab.CELLS[0] and report['center'] == position
        unchanged(before, flags)

        directory = scratch / 'third shot blocked'
        directory.mkdir()
        blocked = directory / '03-south.png'
        blocked.write_bytes(b'pre-existing artifact')
        result = run('survey', *from_open, '--output-dir', directory, code=2)
        assert result['error']['code'] == 'artifact_write_failed', result
        details = result['error']['details']
        assert details['stage'] == 'south' and details['frames_saved'] == 2 and details['view_restored'] is True, result
        assert {file.name for file in directory.iterdir()} == {'01-north.png', '02-east.png', blocked.name}
        assert blocked.read_bytes() == b'pre-existing artifact'
        unchanged(before, flags)

        directory = scratch / 'six views'
        reply = run('survey', '--cell', lab.CELLS[1], '--radius', '120', '--max-width', '640', '--output-dir', directory)
        report = verify_survey(reply, directory, 6)
        after = run('status')['data']
        arrival = report['views'][0]
        assert report['loaded_cell'] == after['render']['loaded_cell'] == lab.CELLS[1]
        assert arrival['camera'] == after['render']['camera'] != before['render']['camera']
        assert after['context']['scene'] != before['context']['scene']
        for key in ('revision', 'document', 'target'):
            assert after['context'][key] == before['context'][key]
        assert after['unsaved_changes'] == before['unsaved_changes'] == 0
        assert after['next_undo'] == before['next_undo']
        assert call('set_view_options') == flags
        check_png(Path(arrival['artifact']['path']))
        log = (state / 'logs/editor.log').read_text('utf8')
        assert f'at {lab.GAME}, MO2 {mo2} / {lab.PROFILE},' in log
        assert 'AI bridge: listening' not in log
    finally:
        if gui.poll() is None:
            gui.terminate()
            gui.wait(timeout=10)
        assert lab.sha(plugin) == fixture['plugin_sha256']
        assert lab.sha(lab.LAB / fixture['plugin']) == fixture['plugin_sha256']
        assert lab.protected(fixture) == protected
    print('Five views, third-shot failure and restoration, six views with arrival: OK')


if __name__ == '__main__':
    main()
