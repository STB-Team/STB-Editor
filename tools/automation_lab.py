"""Build and exercise an editor-only Skyrim SE fixture (Windows, Python 3.11+).

Prepare from a real game/profile and an existing nonlocalized ESP, for example:
  python tools/automation_lab.py prepare --source-game <game> --source-profile <profile-dir> --source-plugin <esp>
The profile is reduced to an explicit plugin/master allowlist; no MO2 or Skyrim process is started.
The archive set is minimal at the vanilla BSA level, not a per-cell repack (about 9 GB).
  python tools/automation_lab.py verify
  python tools/automation_lab.py run --cell RiverwoodSleepingGiantInn --autotest-save
Run copies the checkout build, writes a BMP and logs under runs/, and restores the lab settings.
Use a checkout build with STB_EDITOR_STATE_DIR support; never use the installed editor.
"""

import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import tempfile


REPO = Path(__file__).absolute().parents[1]
LAB = REPO / "build" / "automation-lab"
GAME = LAB / "game"
MO2 = LAB / "mo2"
PROFILE = "AutomationLab"
PROFILE_DIR = MO2 / "profiles" / PROFILE
MOD = "Editor automation input"
MOD_DIR = MO2 / "mods" / MOD
STATE = LAB / "state"
MANIFEST = LAB / "fixture.json"
DEFAULT_EDITOR = REPO / "src/Editor.App/bin/Debug/net10.0-windows/win-x64/STBEditor.dll"
STATE_ENV = "STB_EDITOR_STATE_DIR"
CELLS = ("RiverwoodSleepingGiantInn", "BleakFallsBarrow01")
ARCHIVES = [*(f"Skyrim - Meshes{i}.bsa" for i in range(2)),
            *(f"Skyrim - Textures{i}.bsa" for i in range(9)), "Skyrim - Patch.bsa"]
OFFICIAL = {name.casefold(): name for name in (
    "Skyrim.esm", "Update.esm", "Dawnguard.esm", "HearthFires.esm", "Dragonborn.esm")}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def independent(path):
    """Reject redirection (including mounted folders) and existing linked files."""
    for component in (*reversed(path.parents), path):
        try:
            info = component.lstat()
        except FileNotFoundError:
            return
        require(not info.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT,
                f"Reparse point not allowed: {component}")
        if component == path and stat.S_ISREG(info.st_mode):
            require(info.st_nlink == 1, f"Hard link not allowed: {component}")


def audit_tree(path):
    independent(path)
    if path.is_dir():
        for entry in path.iterdir():
            audit_tree(entry)


def sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def snapshot(path):
    try:
        info = path.stat()
    except FileNotFoundError:
        return None
    return (info.st_ino, info.st_size, info.st_mtime_ns, sha(path))


def local_appdata():
    # Match the Windows known folder used by Environment.GetFolderPath, not an inherited variable.
    buffer = ctypes.create_unicode_buffer(260)
    require(ctypes.windll.shell32.SHGetFolderPathW(None, 28, None, 0, buffer) == 0,
            "Cannot determine LocalAppData")
    return Path(buffer.value)


def protected(manifest):
    profile = Path(manifest["source_profile"])
    editor = local_appdata() / "STBEditor"
    paths = [Path(manifest["source_plugin"]), profile.parent.parent / "ModOrganizer.ini",
             editor / "settings.json", editor / "layout.ini", editor / "logs/editor.log"]
    paths.extend(p for p in profile.iterdir() if p.is_file())
    return {str(p): snapshot(p) for p in paths}


def read_header(path):
    with path.open("rb") as f:
        header = f.read(24)
        require(len(header) == 24 and header[:4] == b"TES4", f"Missing TES4 header: {path}")
        size, flags = struct.unpack_from("<II", header, 4)
        require(size <= 1024 * 1024, f"Unexpected TES4 header size: {path}")
        data = f.read(size)
    require(len(data) == size, f"Truncated TES4 header: {path}")
    masters = []
    offset = 0
    while offset < size:
        sig, length = struct.unpack_from("<4sH", data, offset)
        offset += 6
        end = offset + length
        require(end <= size, f"Truncated TES4 subrecord: {path}")
        if sig == b"MAST":
            masters.append(data[offset:end].removesuffix(b"\0").decode("ascii"))
        offset = end
    return flags, masters


def profile_files(order, name):
    return {
        MO2 / "ModOrganizer.ini": f"[General]\nselected_profile=@ByteArray({PROFILE})\n",
        PROFILE_DIR / "modlist.txt": f"+{MOD}\n",
        PROFILE_DIR / "loadorder.txt": "\n".join([*order, name, ""]),
        PROFILE_DIR / "plugins.txt": f"*{name}\n",
        PROFILE_DIR / "settings.ini": "[General]\nLocalSettings=true\n",
        PROFILE_DIR / "Skyrim.ini": "[General]\nsLanguage=ENGLISH\n[Archive]\n"
        f"sResourceArchiveList={', '.join(ARCHIVES[:2])}\n"
        f"sResourceArchiveList2={', '.join(ARCHIVES[2:])}\nsResourceArchiveListBeta=\n",
    }


def seed_settings(plugin):
    return (json.dumps({"GameFolder": str(GAME), "Mo2Folder": str(MO2), "Mo2Profile": PROFILE,
                        "ActivePluginPath": str(plugin), "AiBridge": False, "AiBridgeEdits": False,
                        "AiBridgeScripts": False}, indent=2) + "\n").encode("utf-8")


def prepare(args):
    source_game, source_profile, source_plugin = (
        Path(p).resolve(strict=True) for p in (args.source_game, args.source_profile, args.source_plugin))
    require(source_profile.parent.name.casefold() == "profiles" and (source_profile / "plugins.txt").is_file(),
            "--source-profile must be a real MO2 profiles/<name> directory")
    active = (source_profile / "plugins.txt").read_text(encoding="utf-8-sig", errors="surrogateescape")
    require(any(line.strip().casefold() == f"*{source_plugin.name.casefold()}" for line in active.splitlines()),
            f"{source_plugin.name} is not active in {source_profile}")
    require(not any(p.is_relative_to(LAB) for p in (source_game, source_profile, source_plugin)),
            "Fixture cannot be its own source")
    source_data = source_game / "Data"
    flags, masters = read_header(source_plugin)
    require(source_plugin.suffix.lower() == ".esp" and not flags & 0x81 and masters,
            "Choose an existing, nonlocalized, non-master ESP with masters")
    order = []

    def add_master(name):
        require(name.casefold() in OFFICIAL, f"Only official source masters are supported: {name}")
        name = OFFICIAL[name.casefold()]
        if name not in order:
            for parent in read_header(source_data / name)[1]:
                add_master(parent)
            order.append(name)

    for name in ("Skyrim.esm", *masters):
        add_master(name)
    plugin = MOD_DIR / source_plugin.name
    copies = {GAME / "SkyrimSE.exe": source_game / "SkyrimSE.exe",
              plugin: source_plugin,
              **{GAME / "Data" / name: source_data / name for name in (*order, *ARCHIVES)}}
    for master in order:
        for ext in ("strings", "dlstrings", "ilstrings"):
            filename = f"{Path(master).stem}_english.{ext}"
            for folder in ("Strings", "RUSSIAN strings"):
                source = source_data / folder / filename
                if source.is_file():
                    copies[GAME / "Data/Strings" / filename] = source
                    break
    sizes = {str(dest.relative_to(LAB)): source.stat().st_size for dest, source in copies.items()}
    manifest = {"source_profile": str(source_profile), "source_plugin": str(source_plugin),
                "plugin": str(plugin.relative_to(LAB)), "plugin_sha256": sha(source_plugin),
                "masters": masters, "order": order, "sizes": sizes}
    before = protected(manifest)
    independent(LAB)
    require(not LAB.exists(), f"Already exists: {LAB}; verify or move it aside before preparing again")
    LAB.parent.mkdir(exist_ok=True)
    require(shutil.disk_usage(LAB.parent).free > sum(sizes.values()), "Insufficient disk space for local copies")
    with tempfile.TemporaryDirectory(prefix="automation-lab-", dir=LAB.parent) as temp:
        stage = Path(temp) / "fixture"
        for dest, source in copies.items():
            target = stage / dest.relative_to(LAB)
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, target)
        for dest, content in profile_files(order, source_plugin.name).items():
            target = stage / dest.relative_to(LAB)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(content.encode("utf-8"))
        (stage / "mo2/overwrite").mkdir()
        (stage / "state").mkdir()
        (stage / "state/settings.json").write_bytes(seed_settings(plugin))
        (stage / MANIFEST.name).write_text(json.dumps(manifest, indent=2), encoding="utf-8")
        require(protected(manifest) == before, "Production profile/settings changed during preparation")
        stage.rename(LAB)
    verify()


def verify():
    independent(MANIFEST)
    manifest = json.loads(MANIFEST.read_text(encoding="utf-8"))
    source = Path(manifest["source_plugin"])
    plugin = MOD_DIR / source.name
    require(plugin == LAB / manifest["plugin"], "Unexpected physical ESP path")
    for folder in (GAME, MO2, STATE):
        audit_tree(folder)
    for relative, size in manifest["sizes"].items():
        path = LAB / relative
        require(path.stat().st_size == size, f"Input size has changed: {path}")
    plugin_hash = manifest["plugin_sha256"]
    require(sha(plugin) == sha(source) == plugin_hash and not os.path.samefile(plugin, source),
            "Source/scratch ESP no longer match their clean SHA-256 or are not independent")
    require(not plugin.stat().st_file_attributes & stat.FILE_ATTRIBUTE_READONLY, "Scratch ESP is read-only")
    require(read_header(plugin)[1] == manifest["masters"], "Scratch ESP masters changed")
    require(set(p.name for p in (GAME / "Data").iterdir() if p.suffix.lower() in {".esp", ".esm", ".esl"})
            == set(manifest["order"]) and set(MOD_DIR.iterdir()) == {plugin}
            and not any((MO2 / "overwrite").iterdir()), "Unexpected plugin/override in the load order")
    for path, content in profile_files(manifest["order"], source.name).items():
        require(path.read_text(encoding="utf-8") == content, f"Scratch profile changed: {path}")
    settings = STATE / "settings.json"
    require(settings.read_bytes() == seed_settings(plugin), "Lab settings do not match the clean baseline")
    print(f"Profile: {PROFILE_DIR}\nESP: {plugin}\nESP SHA-256: {plugin_hash}\n"
          f"Masters: {', '.join(manifest['masters'])}\nState: {STATE}", flush=True)
    return manifest


def run(args):
    manifest = verify()
    before = protected(manifest)
    editor = Path(os.path.abspath(args.editor_dll))
    independent(editor)
    require(editor.name.lower() == "stbeditor.dll" and editor.is_relative_to(REPO)
            and not editor.is_relative_to(LAB), "Use a checkout STBEditor.dll build outside the fixture")
    require(STATE_ENV.encode("utf-16-le") in editor.read_bytes(), "Editor build lacks the lab state override")
    dotnet = Path(os.environ["ProgramFiles"]) / "dotnet/dotnet.exe"
    if not dotnet.is_file():
        dotnet = shutil.which("dotnet")
    require(dotnet, "Cannot find dotnet")
    audit_tree(editor.parent)
    runs = LAB / "runs"
    independent(runs)
    runs.mkdir(exist_ok=True)
    output = Path(tempfile.mkdtemp(prefix=f"{args.cell}-", dir=runs))
    # Use one state directory per process, so interrupted runs never affect the clean baseline.
    state = output / "state"
    state.mkdir()
    settings = state / "settings.json"
    baseline = (STATE / settings.name).read_bytes()
    settings.write_bytes(baseline)
    copied = shutil.copytree(editor.parent, output / "editor") / editor.name
    screenshot = output / "scene.bmp"
    log = state / "logs/editor.log"
    command = [str(dotnet), str(copied), "--game", str(GAME), "--mo2", str(MO2), "--profile", PROFILE,
               "--open", "--cell", args.cell, "--screenshot", str(screenshot)]
    if args.autotest_save:
        command.extend(("--autotest-save", str(output), "--pick", args.pick))
    if args.autotest_ai_placement:
        command.extend(("--autotest-ai-placement", str(output)))
    env = {**os.environ, STATE_ENV: str(state)}
    env.pop("STB_EDITOR_SAVE_TOKEN", None)
    print(f"Run: {output}", flush=True)
    changed = False
    try:
        subprocess.run(command, cwd=output, env=env, timeout=args.timeout, check=True)
        require(screenshot.is_file() and screenshot.stat().st_size > 54, "Editor did not produce a BMP")
        journal = log.read_text(encoding="utf-8")
        require(f"at {GAME}, MO2 {MO2} / {PROFILE}," in journal, "Editor did not open the lab profile")
        require(re.search(rf"\[Info\] cell {re.escape(args.cell)}: [1-9][0-9]* objects,", journal),
                "Editor did not load the requested scene")
        require(re.search(r"render stats: .* [1-9][0-9]* draws,", journal), "Editor did not render scene geometry")
        require(f"active file: {LAB / manifest['plugin']}, next FormID " in journal,
                "Editor did not resolve the physical lab ESP")
        if args.autotest_save:
            require((output / "STBEditorAutotest.esp").is_file() and "autotest: reloaded" in journal,
                    "Autotest did not save and reload its separate scratch ESP")
        if args.autotest_ai_placement:
            require("autotest-ai-placement: all-or-nothing" in journal, "AI placement autotest did not complete")
    finally:
        changed = not settings.is_file() or settings.read_bytes() != baseline
        settings.write_bytes(baseline)
        require(settings.read_bytes() == baseline, "Lab settings restoration failed")
        after = protected(manifest)
        altered = [key for key in before.keys() | after.keys() if before.get(key) != after.get(key)]
        require(not altered, f"Production state changed (not overwritten): {altered}")
        require(sha(LAB / manifest["plugin"]) == manifest["plugin_sha256"], "Loaded ESP changed")
        print(f"Lab settings restored (editor rewrote them: {changed}); source ESP, production settings/profile and loaded ESP unchanged.")
    require(changed, "Editor did not exercise isolated settings writes")
    print(f"BMP: {screenshot}\nLog: {log}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="action", required=True)
    prepare_cmd = commands.add_parser("prepare")
    for name in ("game", "profile", "plugin"):
        prepare_cmd.add_argument(f"--source-{name}", required=True)
    commands.add_parser("verify")
    run_cmd = commands.add_parser("run")
    run_cmd.add_argument("--editor-dll", default=DEFAULT_EDITOR)
    run_cmd.add_argument("--cell", choices=CELLS, default=CELLS[0])
    autotest = run_cmd.add_mutually_exclusive_group()
    autotest.add_argument("--autotest-save", action="store_true")
    autotest.add_argument("--autotest-ai-placement", action="store_true")
    run_cmd.add_argument("--pick", default="0.5,0.5", help="Viewport fractions for --autotest-save")
    run_cmd.add_argument("--timeout", type=int, default=45)
    args = parser.parse_args()
    if os.name != "nt":
        parser.error("The fixture runs on Windows")
    try:
        {"prepare": lambda: prepare(args), "verify": verify, "run": lambda: run(args)}[args.action]()
    except (OSError, ValueError, subprocess.SubprocessError, struct.error) as error:
        parser.exit(1, f"automation lab: {error}\n")


if __name__ == "__main__":
    main()
